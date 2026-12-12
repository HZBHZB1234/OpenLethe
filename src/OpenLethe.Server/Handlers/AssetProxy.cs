using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenLethe.Server.Handlers;

/// The client's Addressables traffic, answered from this machine.
///
/// The redirect plugin points the game's CDN requests here, so that once the launcher has run
/// the game talks to nothing but 127.0.0.1. Each request carries the original CDN host as its
/// first path segment: the CDN is three buckets - `download.` for the Addressables content,
/// `downloadfmod.` for the FMOD patch manifest, `downloadcommon.` for the localize one - and a
/// manifest answered from the wrong bucket is a 404, which the client reports as "the network is
/// unstable".
///
/// This route is a **miss handler**, not a cache: Unity checks its download cache before it
/// sends anything, so a bundle the machine already carries never becomes a request at all
/// (measured: 1621 of the catalog's 1624 bundles are remote and all 1621 were already cached,
/// while the 3 that are not are the ones the Steam install ships and the local provider serves
/// off disk). What actually arrives here:
///
///   1. `catalog_S1.hash` / `catalog_S1.bin` - the client's content check. Four sources, in
///      order: a copy this machine fetched within `AssetCacheTtlSeconds` (default 10 min), the
///      CDN (what vanilla gets), a stale copy of the CDN file, the client's own Addressables cache
///      (the catalog it downloaded together with the bundles it currently holds), and finally the
///      Steam copy. The Steam copy is last for a reason: on this machine the install catalog and
///      the CDN catalog share all 1624 bundles but 12 of them have a different content hash, and
///      the Unity cache only holds the CDN's - answering with the install copy made the client ask
///      for 585 MiB it already had. `AssetCatalogSource=bundled` still forces the install copy
///      (offline/debug), and a failed CDN fetch falls back to the cached/downloaded copy.
///   2. a bundle (`..._&lt;32hex&gt;.bundle`) that the client did **not** have cached - the 32-hex
///      is the cache's inner directory name, so a local copy is found without parsing the
///      catalog; failing that, `AssetFetchMode=cdn` fetches it from the official CDN (with the
///      gate header the client itself does not send), private fetches it from the operator's
///      mirror only, and local answers 404. See <see cref="AssetUpstream"/> for the three modes
///      and the one rule they must never break: no Project Moon origin when the mode forbids it.
///   3. small text files (data-patch manifests, hashes) - freshness first, then `cdn` fetches and
///      keeps a local copy; when the CDN is unreachable the copy is replayed, and `local` serves it
///      directly. This is what makes the second, fully offline launch work: the two patch manifests
///      are asked for on every launch and have no bundled equivalent.
///   4. anything else under the build path - same three modes.
///
/// Nothing here ever touches the Steam-managed bundles under `StreamingAssets/aa`: those are
/// resolved by Addressables' local provider through `{Addressables.RuntimePath}` and never
/// become an HTTP request.
public static class AssetProxy
{
    private const string DefaultCdnBase = AssetFiles.DefaultCdnBase;

    /// <summary>
    /// The CDN is gated: without this header every path answers 403, and the value is checked
    /// exactly (not merely "present"). It is the same value Lethe fetches from its own server,
    /// so a rotation means this default has to be updated - hence the config override and the
    /// hint in the 403 log line.
    /// </summary>
    private const string CdnGateHeader = AssetFiles.CdnGateHeader;

    private const string DefaultCdnHeaderValue = AssetFiles.DefaultCdnHeaderValue;

    /// <summary>Budget for the catalog fetch. A blackholed CDN must not stall the title screen.</summary>
    private static readonly TimeSpan CatalogFetchBudget = TimeSpan.FromSeconds(60);

    /// <summary>Budget for a small patch manifest; it is tiny, so waiting longer helps nobody.</summary>
    private static readonly TimeSpan SmallFetchBudget = TimeSpan.FromSeconds(20);

    private static readonly Regex Hex32 = new("[0-9a-fA-F]{32}", RegexOptions.Compiled);

    public static IEndpointRouteBuilder MapAssetProxy(this IEndpointRouteBuilder app)
    {
        var paths = app.ServiceProvider.GetRequiredService<LocalPaths>();
        var cfg = app.ServiceProvider.GetRequiredService<IConfiguration>();

        var log = app.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(AssetProxy));

        // Shell, local or private upstream - and `private` refuses to start when its configuration
        // cannot keep the promise (no upstream, or an official one). See AssetUpstream.
        var mode = AssetUpstream.ModeOf(cfg);
        var localOnly = mode == AssetMode.Local;
        var cdnBase = (cfg["AssetCdnBase"] ?? (mode == AssetMode.Cdn ? DefaultCdnBase : "")).TrimEnd('/');
        var cdnMap = AssetUpstream.MapOf(cfg);
        AssetUpstream.Validate(mode, cdnBase, cdnMap, log);

        var cdnHeader = cfg["AssetCdnHeader"] ?? DefaultCdnHeaderValue;

        // `bundled` is an explicit request for the install copy; `local` means "never touch the
        // network", so it uses the client's cached catalog (which is what its bundles were
        // downloaded against) and only falls back to the install copy.
        var preferBundled = string.Equals(cfg["AssetCatalogSource"], "bundled", StringComparison.OrdinalIgnoreCase);
        var catalogFromCdn = !preferBundled && !localOnly;
        var modeName = AssetUpstream.NameOf(mode);

        // The launch decision has to be visible in one line: the client checks it through
        // /portablelethe/info, and a human reading server.log must reach the same conclusion.
        log.LogInformation(
            "aa: asset mode={Mode} upstream={Upstream} map={Map} catalog={CatalogSource} gate-header={Gate}",
            modeName,
            cdnBase.Length == 0 ? "(none)" : cdnBase,
            cdnMap.Count == 0 ? "(none)" : string.Join(" ", cdnMap.Select(p => $"{p.Key}=>{p.Value}")),
            cfg["AssetCatalogSource"] ?? "cdn",
            string.IsNullOrEmpty(cdnHeader) ? "(none)" : cdnHeader);

        if (mode == AssetMode.Private && !cdnMap.ContainsKey("downloadfmod.limbuscompanycdn.org"))
        {
            // Not fatal - a private mirror may well carry both buckets under one base - but it is
            // the single most likely reason a community launch asks for two files and gets 404s.
            log.LogWarning(
                "aa: private 模式下 downloadfmod/downloadcommon 两个桶没有单独的映射；"
                + "若镜像只搬了 Addressables 那棵树，这两个补丁清单会 404。"
                + "可用 AssetCdnMap=\"downloadfmod.limbuscompanycdn.org=<镜像>;downloadcommon.limbuscompanycdn.org=<镜像>\" 指定，"
                + "或把这两个文件放进 state\\aacache\\files\\ 让本地缓存应答。");
        }

        if (preferBundled)
        {
            // The one setting that makes the client ask for downloads it can never finish: the
            // install catalog names bundle files the CDN has since re-issued under different
            // content hashes, so every one of them answers 404 upstream. `bundled` also skips
            // ClientCatalog below, which is why the client cache stays empty and the same
            // prompt returns on every launch. Say so once, at startup, with the fix.
            app.ServiceProvider.GetRequiredService<ILoggerFactory>()
                .CreateLogger(typeof(AssetProxy))
                .LogWarning(
                    "aa: AssetCatalogSource=bundled —— 将用游戏安装目录里的 catalog 应答。它与本机 Unity 缓存"
                    + "通常不是同一次构建：客户端会提示内容更新，而清单点名的文件在上游可能已 404，"
                    + "于是每次启动都要求下载同一批文件。把 launcher.json 的 AssetCatalogSource 改成 cdn"
                    + "（启动页「资源清单来源」→「官方 CDN」）即可修复。");
        }

        var cacheRoot = AssetFiles.ResolveRoot(cfg, paths);
        var ttl = AssetFiles.Ttl(cfg);

        var cache = new UnityBundleCache();
        var trace = new AssetTrace(20);
        var localMisses = new FaultBatch(8);
        var upstreamMisses = new FaultBatch(8);

        app.MapGet("/portablelethe/aa/{**path}", async (
            string path, HttpContext ctx, IHttpClientFactory http, ILoggerFactory logs,
            CancellationToken ct) =>
        {
            var log = logs.CreateLogger(typeof(AssetProxy));

            var rel = Normalize(path);
            if (rel is null) return Results.BadRequest();

            // The redirect keeps the CDN host as the first segment (see RedirectPlugin): the
            // CDN is several buckets - `download.` for content, `downloadfmod.` for the FMOD
            // patch manifest, `downloadcommon.` for the localize one - and replaying them all
            // against a single host answers 404 on two of the three.
            var origin = ResolveOrigin(mode, TakeOrigin(ref rel), cdnBase, cdnMap) ?? "";

            var name = Path.GetFileName(rel);

            var catalogFile =
                Is(name, "catalog_S1.hash") || Is(name, "catalog.hash") ? "catalog.hash" :
                Is(name, "catalog_S1.bin") || Is(name, "catalog.bin") ? "catalog.bin" :
                null;

            if (catalogFile is not null)
            {
                // The catalog decides whether the client believes its bundle cache is complete,
                // and the hash file alone is often all it asks for (the bin is skipped when the
                // hash matches the one it already holds). Prefer the source whose bundle hashes
                // match the machine's Unity cache, not the newest-looking one.
                if (catalogFromCdn)
                {
                    var fresh = AssetFiles.Existing(cacheRoot, rel);
                    if (AssetFiles.IsFresh(fresh, ttl))
                    {
                        // Two labels, not one: a copy this process fetched (the prefetcher, or an
                        // earlier request in the same launch) says "the warm-up worked", while a
                        // copy inside the window says "the window worked". Support logs need to tell
                        // those apart - see AssetFiles' class comment for why it matters.
                        trace.Record(log, rel, AssetFiles.WrittenByThisLaunch(fresh)
                            ? "cached catalog (this launch)"
                            : "cached catalog (ttl)");
                        return Results.File(fresh!, "application/octet-stream");
                    }

                    var bytes = await FetchBytesAsync(origin, rel, ctx.Request.QueryString.Value ?? "",
                        cdnHeader, http, log, CatalogFetchBudget, ct);
                    if (bytes is not null)
                    {
                        AssetFiles.Store(cacheRoot, rel, bytes, AssetFiles.MaxCatalogBytes);
                        AssetFiles.Record(cacheRoot, "catalog." + Path.GetExtension(rel).TrimStart('.'),
                            rel, origin);
                        trace.Record(log, rel, "cdn catalog");
                        return Results.Bytes(bytes, "application/octet-stream");
                    }

                    log.LogWarning(
                        "aa: {Path} unreachable; answering with what this machine already has",
                        rel);
                }

                // A copy of the CDN file fetched earlier: it is the same content the client's
                // Unity cache was built against, only older than the TTL.
                if (AssetFiles.Existing(cacheRoot, rel) is { } staleCdn)
                {
                    trace.Record(log, rel, "cached catalog (stale)");
                    return Results.File(staleCdn, "application/octet-stream");
                }

                if (!preferBundled && ClientCatalog(catalogFile) is { } fromCache)
                {
                    trace.Record(log, rel, "cached catalog");
                    return fromCache;
                }

                trace.Record(log, rel, "bundled catalog");
                return ServeBundled(paths, catalogFile, log);
            }

            if (cache.Find(rel) is { } cached)
            {
                // Only reachable for a bundle the client did not find in its own cache: Unity
                // checks that before sending, so a cached bundle never becomes a request at all.
                trace.Record(log, rel, "unity cache");
                return Results.File(cached, "application/octet-stream");
            }

            if (localOnly)
            {
                if (IsCacheable(rel) && AssetFiles.Existing(cacheRoot, rel) is { } offline)
                {
                    trace.Record(log, rel, "offline cache");
                    return Results.File(offline, "application/octet-stream");
                }

                trace.Record(log, rel, "local-only miss");
                var localMiss = localMisses.Add(rel);
                if (localMiss.IsNew)
                {
                    log.LogInformation(
                        "aa: [{Count}] {Path} is not in the local cache (AssetFetchMode=local)",
                        localMiss.Distinct, rel);
                }
                if (localMiss.AtLimit)
                {
                    log.LogWarning(
                        "aa: AssetFetchMode=local 下本机缺少 {Count} 个被请求的资源，而该模式绝不联网，"
                        + "客户端会每次启动都要求下载同一批文件。把「缺少资源时」改回「回源官方 CDN」"
                        + "联网跑一次即可补齐，之后再切回 local。",
                        localMiss.Distinct);
                }
                return Results.Text($"not cached: {rel}", "text/plain",
                    statusCode: StatusCodes.Status404NotFound);
            }

            if (IsCacheable(rel))
            {
                // Freshness first: this is the path a launch walks three times per manifest, and
                // neither of them changed in the last month.
                var fresh = AssetFiles.Existing(cacheRoot, rel);
                if (AssetFiles.IsFresh(fresh, ttl))
                {
                    trace.Record(log, rel, AssetFiles.WrittenByThisLaunch(fresh)
                        ? "cached (this launch)"
                        : "cached (ttl)");
                    return Results.File(fresh!, "application/octet-stream");
                }

                // Small text files are buffered rather than streamed: the response has to be
                // kept for the next launch, which cannot happen inside Results.Stream.
                var bytes = await FetchBytesAsync(origin, rel, ctx.Request.QueryString.Value ?? "",
                    cdnHeader, http, log, SmallFetchBudget, ct);
                if (bytes is not null)
                {
                    AssetFiles.Store(cacheRoot, rel, bytes);
                    if (PatchNameFor(name) is { } patchName)
                        AssetFiles.Record(cacheRoot, patchName, rel, origin);
                    trace.Record(log, rel, "cdn");
                    return Results.Bytes(bytes, "application/octet-stream");
                }

                if (AssetFiles.Existing(cacheRoot, rel) is { } offline)
                {
                    trace.Record(log, rel, "offline cache");
                    return Results.File(offline, "application/octet-stream");
                }

                trace.Record(log, rel, "miss");
                return Results.Text("upstream unavailable", "text/plain", statusCode: 502);
            }

            trace.Record(log, rel, "cdn");
            return await ProxyAsync(rel, ctx.Request.QueryString.Value ?? "", origin, cdnHeader, http, log,
                upstreamMisses, ct);
        })
        // Bundles are multi-megabyte; the 15s global handler budget is not a download budget.
        .DisableRequestTimeout();

        // The client's policy check. It answers what THIS process resolved - mode, upstream, map,
        // version - so a community launch can prove "this server will not ask the official CDN"
        // before the game sends anything. A package that predates this route answers 404, which
        // the client treats as "cannot promise it" and refuses to launch: silently proceeding is
        // what would hand the two patch-manifest buckets back to `downloadfmod.limbuscompanycdn.org`.
        app.MapGet("/portablelethe/info", () => Results.Json(new
        {
            assetMode = modeName,
            assetUpstream = cdnBase,
            assetMap = cdnMap,
            assetCatalogSource = cfg["AssetCatalogSource"] ?? "cdn",
            officialFallback = mode == AssetMode.Cdn,
            version = ReadServerVersion(paths),
        }));

        return app;
    }

    /// <summary>Version marker the packaging script writes into the package.</summary>
    private static string? ReadServerVersion(LocalPaths paths)
    {
        try
        {
            var file = Path.Combine(paths.ContentRoot, "server-version.json");
            if (!File.Exists(file)) return null;

            using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
            return doc.RootElement.TryGetProperty("version", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static IResult ServeBundled(LocalPaths paths, string fileName, ILogger log)
    {
        if (string.IsNullOrWhiteSpace(paths.GameDir))
            return Results.Text("no game dir configured", "text/plain", statusCode: 404);

        var file = Path.Combine(paths.GameDir, "LimbusCompany_Data", "StreamingAssets", "aa", fileName);
        if (!File.Exists(file))
            return Results.Text($"{fileName} missing from the game install", "text/plain", statusCode: 404);

        // Never silent: answering with the install copy is the start of a phantom content update,
        // because it names bundle files this machine's cache (and often the CDN) no longer carries.
        log.LogWarning(
            "aa: 用游戏安装目录的 {File} 应答（AssetCatalogSource=bundled 或客户端无缓存）："
            + "它可能与本机 Unity 缓存不是同一次构建，据此算出的“内容更新”可能永远下不完",
            fileName);
        return Results.File(file, "application/octet-stream");
    }

    /// <summary>
    /// The remote catalog the client itself downloaded, kept next to its persistent data
    /// (<c>LocalLow\ProjectMoon\LimbusCompany\com.unity.addressables</c>). Its hash and the
    /// bundle cache were produced together, so replaying it offline cannot invent a content
    /// update - unlike the Steam copy, which comes from a different build of the depot.
    /// </summary>
    private static IResult? ClientCatalog(string catalogFile)
    {
        var dir = ClientAddressablesDir();
        if (dir is null) return null;

        foreach (var alias in CatalogAliases(catalogFile))
        {
            var file = Path.Combine(dir, alias);
            if (File.Exists(file)) return Results.File(file, "application/octet-stream");
        }

        return null;
    }

    private static string? ClientAddressablesDir()
    {
        var localLow = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "AppData", "LocalLow", "ProjectMoon", "LimbusCompany", "com.unity.addressables");

        return Directory.Exists(localLow) ? localLow : null;
    }

    /// <summary>
    /// Both spellings are in use: the remote side ships <c>catalog_S1.*</c> while the Steam
    /// install carries <c>catalog.*</c>. The client cache only ever holds the S1 pair, so a
    /// request for the base name is answered with it too.
    /// </summary>
    private static IEnumerable<string> CatalogAliases(string catalogFile)
    {
        yield return catalogFile;

        var ext = Path.GetExtension(catalogFile);
        yield return catalogFile.StartsWith("catalog_S1", StringComparison.OrdinalIgnoreCase)
            ? "catalog" + ext
            : "catalog_S1" + ext;
    }

    private static async Task<IResult> ProxyAsync(
        string rel, string query, string origin, string cdnHeader, IHttpClientFactory http, ILogger log,
        FaultBatch misses, CancellationToken ct)
    {
        var url = $"{origin}/{rel}{query}";
        try
        {
            var client = http.CreateClient(nameof(AssetProxy));
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrEmpty(cdnHeader))
                request.Headers.TryAddWithoutValidation(CdnGateHeader, cdnHeader);

            // Neither the response nor the client is disposed here: the body is written to the
            // client after this method returns, so the JSON/stream has to keep the connection.
            // The write callback below takes ownership of all four instead.
            var res = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

            if (!res.IsSuccessStatusCode)
            {
                var status = (int)res.StatusCode;
                if (res.StatusCode == System.Net.HttpStatusCode.Forbidden)
                {
                    log.LogWarning(
                        "aa: CDN refused {Url} with 403 - the X-Requested-With gate value may have "
                        + "changed (AssetCdnHeader, currently \"{Header}\")", url, cdnHeader);
                }
                else if (status == 404)
                {
                    // The unsatisfiable case: the catalog this machine replayed names a bundle file
                    // the CDN no longer has. One line per distinct path, then the diagnosis - the
                    // reported incident produced 33 identical lines and read like a network fault.
                    var miss = misses.Add(rel);
                    if (miss.IsNew)
                        log.LogWarning("aa: upstream 404 for {Url}", url);
                    if (miss.AtLimit)
                    {
                        log.LogWarning(
                            "aa: 上游已不存在 {Count} 个被请求的资源（本条 {Path}）。catalog 与内容不配套："
                            + "若 catalog 来自游戏安装目录，把 launcher.json 的 AssetCatalogSource 改成 cdn；"
                            + "若已是 cdn，则说明这些文件已被官方重新发布，需要更新服务端或重新对齐本机缓存。",
                            miss.Distinct, rel);
                    }
                }
                else
                {
                    log.LogWarning("aa: upstream {Status} for {Url}", status, url);
                }

                res.Dispose();
                request.Dispose();
                client.Dispose();
                return Results.Text($"upstream {status}", "text/plain", statusCode: 404);
            }

            var type = res.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
            log.LogInformation("aa: {Path} fetched from the CDN", rel);
            // Results are executed after the handler returns, so the response cannot be handed
            // over as a live stream plus a class that owns the disposables: the framework's write
            // callback expresses exactly that lifetime. Nothing is released before the copy
            // finishes, and a client disconnect throws out of CopyToAsync - the usings still run,
            // so the response/request/client cannot leak.
            return Results.Stream(async body =>
            {
                using var ownedResponse = res;
                using var ownedRequest = request;
                using var ownedClient = client;
                using var upstream = await res.Content.ReadAsStreamAsync(ct);
                await upstream.CopyToAsync(body, ct);
            }, type);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            // A dead CDN must not take the server down with it: answer the client and move on.
            log.LogWarning("aa: upstream failed for {Url}: {Message}", url, e.Message);
            return Results.Text("upstream unavailable", "text/plain", statusCode: 502);
        }
    }

    private static bool Is(string name, string expected) =>
        name.Equals(expected, StringComparison.OrdinalIgnoreCase);

    /// Rejects traversal and empty paths; the rest is passed through verbatim because the same
    /// relative path is meaningful both to the CDN and to the cache.
    private static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        var rel = path.Replace('\\', '/').Trim('/');
        if (rel.Length == 0 || rel.Contains("..", StringComparison.Ordinal) || rel.Contains('\0'))
            return null;

        return rel;
    }

    /// <summary>
    /// Splits the optional leading CDN host off the path. Only `*.limbuscompanycdn.org` is
    /// accepted, so a crafted path cannot point the proxy at an arbitrary origin; anything else
    /// stays part of the relative path and keeps the pre-host behaviour.
    /// </summary>
    private static string? TakeOrigin(ref string rel)
    {
        var slash = rel.IndexOf('/');
        if (slash <= 0) return null;

        var head = rel[..slash];
        if (!head.EndsWith(".limbuscompanycdn.org", StringComparison.OrdinalIgnoreCase))
            return null;

        rel = rel[(slash + 1)..];
        return head.ToLowerInvariant();
    }

    /// <summary>
    /// The bucket to fetch from, or null when this process must not fetch it at all. The rule
    /// lives in <see cref="AssetUpstream"/> so the client's `/portablelethe/info` check and this
    /// handler cannot disagree about what "private" means.
    /// </summary>
    private static string? ResolveOrigin(
        AssetMode mode, string? host, string cdnBase, IReadOnlyDictionary<string, string> map) =>
        AssetUpstream.Resolve(mode, host, cdnBase, map);

    /// <summary>
    /// Fetches a small file whole (the catalog is ~6 MB) so a failed upstream can be answered
    /// with a copy this machine already holds instead of a broken response.
    ///
    /// Internal because the startup prefetcher (<see cref="Extraction.AssetPrefetch"/>) warms the
    /// same cache through exactly this path - one implementation, one set of logs, one policy.
    /// </summary>
    internal static async Task<byte[]?> FetchBytesAsync(
        string origin, string rel, string query, string cdnHeader, IHttpClientFactory http, ILogger log,
        TimeSpan budget, CancellationToken ct)
    {
        var url = $"{origin}/{rel}{query}";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(budget);

        try
        {
            using var client = http.CreateClient(nameof(AssetProxy));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrEmpty(cdnHeader))
                request.Headers.TryAddWithoutValidation(CdnGateHeader, cdnHeader);

            using var res = await client.SendAsync(request, timeout.Token);
            if (!res.IsSuccessStatusCode)
            {
                log.LogWarning("aa: upstream {Status} for {Url}", (int)res.StatusCode, url);
                return null;
            }

            log.LogInformation("aa: {Path} fetched from the CDN", rel);
            return await res.Content.ReadAsByteArrayAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("aa: upstream timed out after {Seconds:F0}s for {Url}", budget.TotalSeconds, url);
            return null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            log.LogWarning("aa: upstream failed for {Url}: {Message}", url, e.Message);
            return null;
        }
    }

    // ---------------------------------------------------------------- offline file cache

    /// <summary>
    /// True for the plain-text files the client asks for on every launch: patch manifests and
    /// hashes. Bundles are excluded (they are large and Unity already caches them), and so is
    /// anything carrying a 32-hex content hash.
    /// </summary>
    private static bool IsCacheable(string rel)
    {
        var name = Path.GetFileName(rel);
        if (name.EndsWith(".bundle", StringComparison.OrdinalIgnoreCase)) return false;
        if (Hex32.IsMatch(name)) return false;

        return name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".hash", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The logical name the startup prefetcher replays: the FMOD and localize patch manifests are
    /// asked for on every launch and are not discoverable from the game's own settings.
    /// </summary>
    private static string? PatchNameFor(string fileName) =>
        Is(fileName, "FmodPatchInfo.json") ? "fmod" :
        Is(fileName, "LocalizePatchInfo.json") ? "localize" :
        null;


    /// A per-path latch for the two "this server cannot produce the file the client asked for"
    /// outcomes: a 404 from the upstream CDN, and a miss under <c>AssetFetchMode=local</c>. Both
    /// used to log one line per request, which buries the cause under repeats (the reported case
    /// logged 44 lines for 8 files) and never says what to do about it.
    ///
    /// Thread-safe: the client fires these requests in parallel.
    private sealed class FaultBatch
    {
        private readonly object _gate = new();
        private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
        private readonly int _limit;

        public FaultBatch(int limit) => _limit = limit;

        /// The first <c>_limit</c> distinct paths are reported individually; <c>AtLimit</c> marks
        /// the one call that should summarise, and every later call just counts.
        public (bool IsNew, bool AtLimit, int Distinct) Add(string rel)
        {
            lock (_gate)
            {
                if (_seen.Count >= _limit || !_seen.Add(rel))
                    return (false, false, _seen.Count);

                return (true, _seen.Count == _limit, _seen.Count);
            }
        }
    }

    /// One line per distinct path (the first N), so this layer can be reasoned about from the
    /// log instead of guessed: it says which route actually saw the request and how it answered.
    /// Repeat loads of the same bundle are only counted - a hit here means the client did NOT
    /// have the bundle cached, because Unity checks its cache before sending.
    ///
    /// Thread-safe: the endpoint is a single delegate, so one instance serves every request, and
    /// the client issues them concurrently. A plain HashSet threw
    /// <c>InvalidOperationException: Operations that change non-concurrent collections ...</c>
    /// under exactly that load, which surfaced as a 500 (a network error to the client) on top of
    /// the real 404 and cost the incident report its evidence.
    private sealed class AssetTrace
    {
        private readonly int _limit;
        private readonly object _gate = new();
        private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
        private int _bundledCatalog;
        private int _cachedCatalog;
        private int _cache;
        private int _cdn;
        private int _miss;

        public AssetTrace(int limit) => _limit = limit;

        public void Record(ILogger log, string rel, string source)
        {
            int count;
            int bundledCatalog = 0, cachedCatalog = 0, cache = 0, cdn = 0, miss = 0;

            // Logging stays outside the lock: the counts are snapshotted here and the lines are
            // written afterwards, so a slow sink cannot serialise every request behind it.
            lock (_gate)
            {
                switch (source)
                {
                    case "bundled catalog": _bundledCatalog++; break;
                    case "cached catalog": _cachedCatalog++; break;
                    // The answers that never touch the network: a Unity-cache bundle, a cached
                    // small file, and the catalog copies (this launch, TTL window, stale). The
                    // "this launch" labels are the prefetcher's receipt: the copy exists because
                    // this process fetched it before the client asked.
                    case "cached catalog (this launch)": _cachedCatalog++; break;
                    case "cached catalog (ttl)": _cachedCatalog++; break;
                    case "cached catalog (stale)": _cachedCatalog++; break;
                    case "unity cache": _cache++; break;
                    case "offline cache": _cache++; break;
                    case "cached (this launch)": _cache++; break;
                    case "cached (ttl)": _cache++; break;
                    case "cdn catalog": _cdn++; break;
                    case "cdn": _cdn++; break;
                    default: _miss++; break;
                }

                if (_seen.Count >= _limit || !_seen.Add(rel)) return;

                count = _seen.Count;
                if (count == _limit)
                {
                    bundledCatalog = _bundledCatalog;
                    cachedCatalog = _cachedCatalog;
                    cache = _cache;
                    cdn = _cdn;
                    miss = _miss;
                }
            }

            log.LogInformation("aa: [{Count}] {Source}: {Path}", count, source, rel);

            if (count == _limit)
            {
                log.LogInformation(
                    "aa: 统计 catalog={Catalog} cachedCatalog={CachedCatalog} cache={Cache} cdn={Cdn} miss={Miss}" +
                    "（之后只计数，不再逐条记录）",
                    bundledCatalog, cachedCatalog, cache, cdn, miss);
            }
        }
    }

    /// Maps the 32-hex in a bundle URL to `<outer>/<inner>/__data` under Unity's download cache.
    ///
    /// The directory is scanned lazily and rescanned on a miss: the client itself writes new
    /// entries while it plays, and the whole tree is a couple of thousand directories.
    private sealed class UnityBundleCache
    {
        // Two locks: the map is swapped wholesale (never mutated in place) so a reader always sees
        // a complete scan, and a separate gate keeps the directory walk from running twice at once
        // - the tree is a couple of thousand directories, so a duplicated walk is not free.
        private readonly object _mapGate = new();
        private readonly object _scanGate = new();
        private Dictionary<string, string> _byHex = new(StringComparer.OrdinalIgnoreCase);
        private DateTime _scannedAt = DateTime.MinValue;
        private string? _root;

        public string? Find(string relativePath)
        {
            var hex = Hex32.Match(Path.GetFileName(relativePath));
            if (!hex.Success) return null;

            if (Snapshot().TryGetValue(hex.Value, out var hit)) return hit;

            lock (_scanGate)
            {
                // Another request may have refreshed the map while this one waited for the gate.
                if (Snapshot().TryGetValue(hex.Value, out hit)) return hit;
                if (DateTime.UtcNow - _scannedAt < TimeSpan.FromSeconds(20)) return null;
                Scan();
            }

            return Snapshot().TryGetValue(hex.Value, out hit) ? hit : null;
        }

        private Dictionary<string, string> Snapshot()
        {
            lock (_mapGate) return _byHex;
        }

        private void Scan()
        {
            var refreshed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                _root ??= FindRoot();
                if (_root is not null)
                {
                    foreach (var outer in Directory.EnumerateDirectories(_root))
                    {
                        foreach (var inner in Directory.EnumerateDirectories(outer))
                        {
                            var data = Path.Combine(inner, "__data");
                            if (!File.Exists(data)) continue;

                            var key = Path.GetFileName(inner);
                            refreshed[key] = data;
                        }
                    }
                }
            }
            catch (Exception)
            {
                // A cache scan failure only means "serve from the CDN instead".
            }

            lock (_mapGate) _byHex = refreshed;

            // Only ever touched while holding _scanGate (Scan is called under it), which is also
            // where Find reads it - so "when did we last look" stays consistent.
            _scannedAt = DateTime.UtcNow;
        }

        private static string? FindRoot()
        {
            var localLow = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "AppData", "LocalLow", "Unity");
            if (!Directory.Exists(localLow)) return null;

            return Directory.EnumerateDirectories(localLow)
                .FirstOrDefault(d => Path.GetFileName(d).StartsWith("ProjectMoon", StringComparison.OrdinalIgnoreCase));
        }
    }
}
