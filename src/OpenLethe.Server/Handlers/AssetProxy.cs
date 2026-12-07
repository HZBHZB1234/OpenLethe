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
///   1. `catalog_S1.hash` / `catalog_S1.bin` - the client's content check. Three sources, in
///      order: the CDN (what vanilla gets), the client's own Addressables cache (the catalog it
///      downloaded together with the bundles it currently holds), and finally the Steam copy.
///      The Steam copy is last for a reason: on this machine the install catalog and the CDN
///      catalog share all 1624 bundles but 12 of them have a different content hash, and the
///      Unity cache only holds the CDN's - answering with the install copy made the client ask
///      for 585 MiB it already had. `AssetCatalogSource=bundled` still forces the install copy
///      (offline/debug), and a failed CDN fetch falls back to the cached/downloaded copy.
///   2. a bundle (`..._&lt;32hex&gt;.bundle`) that the client did **not** have cached - the 32-hex
///      is the cache's inner directory name, so a local copy is found without parsing the
///      catalog; failing that, `AssetFetchMode=cdn` fetches it from the official CDN (with the
///      gate header the client itself does not send) and `local` answers 404.
///   3. small text files (data-patch manifests, hashes) - `cdn` fetches and keeps a local copy;
///      when the CDN is unreachable the copy is replayed, and `local` serves it directly. This
///      is what makes the second, fully offline launch work: the two patch manifests are asked
///      for on every launch and have no bundled equivalent.
///   4. anything else under the build path - same two modes.
///
/// Nothing here ever touches the Steam-managed bundles under `StreamingAssets/aa`: those are
/// resolved by Addressables' local provider through `{Addressables.RuntimePath}` and never
/// become an HTTP request.
public static class AssetProxy
{
    private const string DefaultCdnBase = "https://download.limbuscompanycdn.org";

    /// <summary>
    /// The CDN is gated: without this header every path answers 403, and the value is checked
    /// exactly (not merely "present"). It is the same value Lethe fetches from its own server,
    /// so a rotation means this default has to be updated - hence the config override and the
    /// hint in the 403 log line.
    /// </summary>
    private const string CdnGateHeader = "X-Requested-With";

    private const string DefaultCdnHeaderValue = "this_is_header_value";

    /// <summary>
    /// Largest non-bundle response kept for the offline cache. The patch manifests are a few
    /// hundred kilobytes; the limit exists so a stray multi-megabyte "data patch" file is proxied
    /// instead of copied into the state directory.
    /// </summary>
    private const long MaxCachedFileBytes = 4 * 1024 * 1024;

    /// <summary>Budget for the catalog fetch. A blackholed CDN must not stall the title screen.</summary>
    private static readonly TimeSpan CatalogFetchBudget = TimeSpan.FromSeconds(60);

    /// <summary>Budget for a small patch manifest; it is tiny, so waiting longer helps nobody.</summary>
    private static readonly TimeSpan SmallFetchBudget = TimeSpan.FromSeconds(20);

    private static readonly Regex Hex32 = new("[0-9a-fA-F]{32}", RegexOptions.Compiled);

    public static IEndpointRouteBuilder MapAssetProxy(this IEndpointRouteBuilder app)
    {
        var paths = app.ServiceProvider.GetRequiredService<LocalPaths>();
        var cfg = app.ServiceProvider.GetRequiredService<IConfiguration>();

        var localOnly = string.Equals(cfg["AssetFetchMode"], "local", StringComparison.OrdinalIgnoreCase);
        var cdnBase = (cfg["AssetCdnBase"] ?? DefaultCdnBase).TrimEnd('/');
        var cdnHeader = cfg["AssetCdnHeader"] ?? DefaultCdnHeaderValue;

        // `bundled` is an explicit request for the install copy; `local` means "never touch the
        // network", so it uses the client's cached catalog (which is what its bundles were
        // downloaded against) and only falls back to the install copy.
        var preferBundled = string.Equals(cfg["AssetCatalogSource"], "bundled", StringComparison.OrdinalIgnoreCase);
        var catalogFromCdn = !preferBundled && !localOnly;

        var cacheRoot = ResolveCacheRoot(cfg, paths);

        var cache = new UnityBundleCache();
        var trace = new AssetTrace(20);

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
            var origin = ResolveOrigin(TakeOrigin(ref rel), cdnBase);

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
                    var bytes = await FetchBytesAsync(origin, rel, ctx.Request.QueryString.Value ?? "",
                        cdnHeader, http, log, CatalogFetchBudget, ct);
                    if (bytes is not null)
                    {
                        trace.Record(log, rel, "cdn catalog");
                        return Results.Bytes(bytes, "application/octet-stream");
                    }

                    log.LogWarning(
                        "aa: {Path} unreachable; answering with the catalog this machine already has",
                        rel);
                }

                if (!preferBundled && ClientCatalog(catalogFile) is { } fromCache)
                {
                    trace.Record(log, rel, "cached catalog");
                    return fromCache;
                }

                trace.Record(log, rel, "bundled catalog");
                return ServeBundled(paths, catalogFile);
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
                if (IsCacheable(rel) && CachedFile(cacheRoot, rel) is { } offline)
                {
                    trace.Record(log, rel, "offline cache");
                    return offline;
                }

                trace.Record(log, rel, "local-only miss");
                log.LogInformation("aa: {Path} is not in the local cache (AssetFetchMode=local)", rel);
                return Results.Text($"not cached: {rel}", "text/plain",
                    statusCode: StatusCodes.Status404NotFound);
            }

            if (IsCacheable(rel))
            {
                // Small text files are buffered rather than streamed: the response has to be
                // kept for the next launch, which cannot happen inside Results.Stream.
                var bytes = await FetchBytesAsync(origin, rel, ctx.Request.QueryString.Value ?? "",
                    cdnHeader, http, log, SmallFetchBudget, ct);
                if (bytes is not null)
                {
                    StoreCached(cacheRoot, rel, bytes);
                    trace.Record(log, rel, "cdn");
                    return Results.Bytes(bytes, "application/octet-stream");
                }

                if (CachedFile(cacheRoot, rel) is { } offline)
                {
                    trace.Record(log, rel, "offline cache");
                    return offline;
                }

                trace.Record(log, rel, "miss");
                return Results.Text("upstream unavailable", "text/plain", statusCode: 502);
            }

            trace.Record(log, rel, "cdn");
            return await ProxyAsync(rel, ctx.Request.QueryString.Value ?? "", origin, cdnHeader, http, log, ct);
        })
        // Bundles are multi-megabyte; the 15s global handler budget is not a download budget.
        .DisableRequestTimeout();

        return app;
    }

    private static IResult ServeBundled(LocalPaths paths, string fileName)
    {
        if (string.IsNullOrWhiteSpace(paths.GameDir))
            return Results.Text("no game dir configured", "text/plain", statusCode: 404);

        var file = Path.Combine(paths.GameDir, "LimbusCompany_Data", "StreamingAssets", "aa", fileName);
        return File.Exists(file)
            ? Results.File(file, "application/octet-stream")
            : Results.Text($"{fileName} missing from the game install", "text/plain", statusCode: 404);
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
        CancellationToken ct)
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
    /// The bucket to fetch from: an explicit host wins, except for the main bucket, which stays
    /// overridable through `AssetCdnBase` so a mirror can still be configured.
    /// </summary>
    private static string ResolveOrigin(string? host, string cdnBase) =>
        string.IsNullOrEmpty(host) || host.Equals("download.limbuscompanycdn.org", StringComparison.OrdinalIgnoreCase)
            ? cdnBase
            : $"https://{host}";

    /// <summary>
    /// Fetches a small file whole (the catalog is ~6 MB) so a failed upstream can be answered
    /// with a copy this machine already holds instead of a broken response.
    /// </summary>
    private static async Task<byte[]?> FetchBytesAsync(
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
    /// Where small non-bundle responses are kept for offline launches. The launcher sets
    /// PORTABLELETHE_ROOT, and its `state` directory survives server package updates; without
    /// that variable the cache sits next to the server.
    /// </summary>
    private static string ResolveCacheRoot(IConfiguration cfg, LocalPaths paths)
    {
        var configured = cfg["AssetCacheDir"];
        if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured);

        var frameworkRoot = Environment.GetEnvironmentVariable("PORTABLELETHE_ROOT");
        if (!string.IsNullOrWhiteSpace(frameworkRoot))
            return Path.GetFullPath(Path.Combine(frameworkRoot, "state", "aacache"));

        return Path.GetFullPath(Path.Combine(paths.ContentRoot, "aacache"));
    }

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

    private static IResult? CachedFile(string cacheRoot, string rel)
    {
        var full = CachePath(cacheRoot, rel);
        return full is not null && File.Exists(full)
            ? Results.File(full, "application/octet-stream")
            : null;
    }

    private static void StoreCached(string cacheRoot, string rel, byte[] bytes)
    {
        if (bytes.LongLength > MaxCachedFileBytes) return;

        var full = CachePath(cacheRoot, rel);
        if (full is null) return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            var tmp = full + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, full, overwrite: true);
        }
        catch
        {
            // a full disk or a file held open only costs the next offline launch its copy
        }
    }

    private static string? CachePath(string cacheRoot, string rel)
    {
        // rel is already traversal-checked by Normalize; the prefix check is a second line of
        // defence so no URL shape can write outside the cache.
        var root = Path.GetFullPath(cacheRoot);
        var full = Path.GetFullPath(Path.Combine(root, "files", rel.Replace('/', Path.DirectorySeparatorChar)));
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;

        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    /// One line per distinct path (the first N), so this layer can be reasoned about from the
    /// log instead of guessed: it says which route actually saw the request and how it answered.
    /// Repeat loads of the same bundle are only counted - a hit here means the client did NOT
    /// have the bundle cached, because Unity checks its cache before sending.
    private sealed class AssetTrace
    {
        private readonly int _limit;
        private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
        private int _bundledCatalog;
        private int _cachedCatalog;
        private int _cache;
        private int _cdn;
        private int _miss;

        public AssetTrace(int limit) => _limit = limit;

        public void Record(ILogger log, string rel, string source)
        {
            switch (source)
            {
                case "bundled catalog": _bundledCatalog++; break;
                case "cached catalog": _cachedCatalog++; break;
                case "unity cache": _cache++; break;
                case "offline cache": _cache++; break;
                case "cdn catalog": _cdn++; break;
                case "cdn": _cdn++; break;
                default: _miss++; break;
            }

            if (_seen.Count >= _limit || !_seen.Add(rel)) return;

            log.LogInformation("aa: [{Count}] {Source}: {Path}", _seen.Count, source, rel);

            if (_seen.Count == _limit)
            {
                log.LogInformation(
                    "aa: 统计 catalog={Catalog} cachedCatalog={CachedCatalog} cache={Cache} cdn={Cdn} miss={Miss}" +
                    "（之后只计数，不再逐条记录）",
                    _bundledCatalog, _cachedCatalog, _cache, _cdn, _miss);
            }
        }
    }

    /// Maps the 32-hex in a bundle URL to `<outer>/<inner>/__data` under Unity's download cache.
    ///
    /// The directory is scanned lazily and rescanned on a miss: the client itself writes new
    /// entries while it plays, and the whole tree is a couple of thousand directories.
    private sealed class UnityBundleCache
    {
        private readonly Dictionary<string, string> _byHex = new(StringComparer.OrdinalIgnoreCase);
        private DateTime _scannedAt = DateTime.MinValue;
        private string? _root;

        public string? Find(string relativePath)
        {
            var hex = Hex32.Match(Path.GetFileName(relativePath));
            if (!hex.Success) return null;

            if (_byHex.TryGetValue(hex.Value, out var hit)) return hit;

            if (DateTime.UtcNow - _scannedAt < TimeSpan.FromSeconds(20)) return null;
            Scan();

            return _byHex.TryGetValue(hex.Value, out hit) ? hit : null;
        }

        private void Scan()
        {
            _scannedAt = DateTime.UtcNow;
            _byHex.Clear();

            try
            {
                _root ??= FindRoot();
                if (_root is null) return;

                foreach (var outer in Directory.EnumerateDirectories(_root))
                {
                    foreach (var inner in Directory.EnumerateDirectories(outer))
                    {
                        var data = Path.Combine(inner, "__data");
                        if (!File.Exists(data)) continue;

                        var key = Path.GetFileName(inner);
                        _byHex[key] = data;
                    }
                }
            }
            catch (Exception)
            {
                // A cache scan failure only means "serve from the CDN instead".
            }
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
