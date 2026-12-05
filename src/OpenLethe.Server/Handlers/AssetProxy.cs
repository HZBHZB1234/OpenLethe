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
///   1. `catalog_S1.hash` / `catalog_S1.bin` - replayed from the CDN like everything else, because
///      the client's bundle cache is keyed by the *catalog it downloaded*, not by the copy the
///      install carries. Answering with the Steam copy is what manufactures a fake content
///      update: on this machine the two catalogs share all 1624 bundles but 12 of them have a
///      different content hash, and the cache only holds the CDN's - so the client asked for
///      585 MB it already had, while vanilla (which gets the CDN catalog) asked for nothing.
///      `AssetCatalogSource=bundled` forces the Steam copy, and a failed CDN fetch falls back to
///      it so login still works offline.
///   2. a bundle (`..._&lt;32hex&gt;.bundle`) that the client did **not** have cached - the 32-hex
///      is the cache's inner directory name, so a local copy is found without parsing the
///      catalog; failing that, `AssetFetchMode=cdn` fetches it from the official CDN (with the
///      gate header the client itself does not send) and `local` answers 404.
///   3. anything else under the build path (data-patch files, manifests) - same two modes.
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

    private static readonly Regex Hex32 = new("[0-9a-fA-F]{32}", RegexOptions.Compiled);

    public static IEndpointRouteBuilder MapAssetProxy(this IEndpointRouteBuilder app)
    {
        var paths = app.ServiceProvider.GetRequiredService<LocalPaths>();
        var cfg = app.ServiceProvider.GetRequiredService<IConfiguration>();

        var localOnly = string.Equals(cfg["AssetFetchMode"], "local", StringComparison.OrdinalIgnoreCase);
        var cdnBase = (cfg["AssetCdnBase"] ?? DefaultCdnBase).TrimEnd('/');
        var cdnHeader = cfg["AssetCdnHeader"] ?? DefaultCdnHeaderValue;

        // The catalog is replayed from the CDN by default - the same bytes vanilla gets, so the
        // client's content check matches the cache it was filled from. `bundled` forces the copy
        // the Steam install carries (offline, or when someone wants the depot's view); `local`
        // has no network at all, so it also replays the bundled copy.
        var catalogFromCdn = !string.Equals(cfg["AssetCatalogSource"], "bundled", StringComparison.OrdinalIgnoreCase)
                             && !localOnly;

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

            if (catalogFile is not null && !catalogFromCdn)
            {
                trace.Record(log, rel, "bundled catalog");
                return ServeBundled(paths, catalogFile);
            }

            if (catalogFile is not null)
            {
                // Buffered rather than streamed: the file is ~6 MB, and a failed fetch has to be
                // able to fall back instead of handing the client half a catalog.
                var bytes = await FetchBytesAsync(origin, rel, ctx.Request.QueryString.Value ?? "",
                    cdnHeader, http, log, ct);
                if (bytes is null)
                {
                    trace.Record(log, rel, "bundled fallback");
                    log.LogWarning("aa: {Path} unreachable; answering with the copy the game install carries", rel);
                    return ServeBundled(paths, catalogFile);
                }

                trace.Record(log, rel, "cdn catalog");
                return Results.Bytes(bytes, "application/octet-stream");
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
                trace.Record(log, rel, "local-only miss");
                log.LogInformation("aa: {Path} is not in the local cache (AssetFetchMode=local)", rel);
                return Results.Text($"not cached: {rel}", "text/plain",
                    statusCode: StatusCodes.Status404NotFound);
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

    private static async Task<IResult> ProxyAsync(
        string rel, string query, string origin, string cdnHeader,
        IHttpClientFactory http, ILogger log, CancellationToken ct)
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

            var stream = await res.Content.ReadAsStreamAsync(ct);
            var type = res.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
            log.LogInformation("aa: {Path} fetched from the CDN", rel);
            return Results.Stream(new UpstreamBody(stream, res, request, client), type);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            // A dead CDN must not take the server down with it: answer the client and move on.
            log.LogWarning("aa: upstream failed for {Url}: {Message}", url, e.Message);
            return Results.Text("upstream unavailable", "text/plain", statusCode: 502);
        }
    }

    /// <summary>
    /// The upstream response body, handed to the framework as-is. Results are executed after the
    /// handler returns, so disposing the `HttpResponseMessage` there would close the connection
    /// before a single byte reaches the client - this stream owns the response instead and
    /// releases it once the copy is done.
    /// </summary>
    private sealed class UpstreamBody : Stream
    {
        private readonly Stream _inner;
        private readonly IDisposable[] _owned;

        public UpstreamBody(Stream inner, params IDisposable[] owned)
        {
            _inner = inner;
            _owned = owned;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { _inner.Dispose(); } catch (Exception) { /* the copy already failed */ }
                foreach (var item in _owned)
                {
                    try { item.Dispose(); } catch (Exception) { /* same */ }
                }
            }

            base.Dispose(disposing);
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
    /// with the copy the install carries instead of a broken catalog.
    /// </summary>
    private static async Task<byte[]?> FetchBytesAsync(
        string origin, string rel, string query, string cdnHeader,
        IHttpClientFactory http, ILogger log, CancellationToken ct)
    {
        var url = $"{origin}/{rel}{query}";
        try
        {
            using var client = http.CreateClient(nameof(AssetProxy));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrEmpty(cdnHeader))
                request.Headers.TryAddWithoutValidation(CdnGateHeader, cdnHeader);

            using var res = await client.SendAsync(request, ct);
            if (!res.IsSuccessStatusCode)
            {
                log.LogWarning("aa: upstream {Status} for {Url}", (int)res.StatusCode, url);
                return null;
            }

            log.LogInformation("aa: {Path} fetched from the CDN", rel);
            return await res.Content.ReadAsByteArrayAsync(ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            log.LogWarning("aa: upstream failed for {Url}: {Message}", url, e.Message);
            return null;
        }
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
        private int _cache;
        private int _cdn;
        private int _miss;

        public AssetTrace(int limit) => _limit = limit;

        public void Record(ILogger log, string rel, string source)
        {
            switch (source)
            {
                case "bundled catalog": _bundledCatalog++; break;
                case "cdn catalog": _cdn++; break;
                case "unity cache": _cache++; break;
                case "cdn": _cdn++; break;
                default: _miss++; break;
            }

            if (_seen.Count >= _limit || !_seen.Add(rel)) return;

            log.LogInformation("aa: [{Count}] {Source}: {Path}", _seen.Count, source, rel);

            if (_seen.Count == _limit)
            {
                log.LogInformation(
                    "aa: 统计 catalog={Catalog} cache={Cache} cdn={Cdn} miss={Miss}（之后只计数，不再逐条记录）",
                    _bundledCatalog, _cache, _cdn, _miss);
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
