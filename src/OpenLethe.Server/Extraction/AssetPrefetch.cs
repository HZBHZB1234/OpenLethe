using System.Text.Json;
using OpenLethe.Server.Handlers;

namespace OpenLethe.Server.Extraction;

/// Warms the three small files the client asks for on every launch - the Addressables catalog
/// hash and the two patch manifests - so the "Starting Game" page never waits for a CDN round trip
/// that it could have paid for 90 seconds earlier (measured: 1.7-3.3 s per catalog hash request,
/// 1.2-1.8 s per manifest, two to three of each per launch).
///
/// Deliberate properties, all of them learned from <see cref="ArtPrewarm"/> and the asset proxy:
///   - it starts after the host can answer `/health` and yields before doing anything, because a
///     hosted service runs synchronously up to its first await and would otherwise hold Kestrel;
///   - it is skipped for a dashboard-only session (nothing is going to ask for those files), for
///     `AssetFetchMode=local` (that mode means "never touch the network"), and when the TTL is
///     disabled (every request refetches anyway, so a warm-up would be pointless);
///   - every fetch goes through the proxy's own `FetchBytesAsync` and lands in the same cache with
///     the same TTL, so there is one policy, not two;
///   - it is a warm-up, never a dependency: a failure is one log line, and the client's request
///     then behaves exactly as it did before this service existed.
public sealed class AssetPrefetch(
    LocalPaths paths,
    IConfiguration cfg,
    IHttpClientFactory http,
    ILogger<AssetPrefetch> logger) : BackgroundService
{
    /// <summary>Short: this happens long before the game's first request, nothing waits for it.</summary>
    private const int StartupDelaySeconds = 2;

    /// <summary>One small file; the catalog hash is 32 bytes, the manifests under a megabyte.</summary>
    private static readonly TimeSpan PerFileBudget = TimeSpan.FromSeconds(8);

    private const string CatalogHashName = "catalog.hash";

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            if (!ShouldRun(out var reason))
            {
                logger.LogInformation("asset prefetch: skipped ({Reason})", reason);
                return;
            }

            // Same lesson as ArtPrewarm: a hosted service runs synchronously up to its first await,
            // and /health has to keep answering while this waits.
            await Task.Yield();
            var delay = cfg.GetValue("AssetPrefetchDelaySeconds", StartupDelaySeconds);
            if (delay > 0) await Task.Delay(TimeSpan.FromSeconds(delay), ct);

            var root = AssetFiles.ResolveRoot(cfg, paths);
            var ttl = AssetFiles.Ttl(cfg);
            var gateHeader = cfg["AssetCdnHeader"] ?? AssetFiles.DefaultCdnHeaderValue;

            // A `private` session must not warm anything it is not allowed to fetch: the recorded
            // targets come from an earlier launch that may well have run in `cdn` mode, whose
            // origins are official hosts. Allowing the replay would be the one way the startup
            // warm-up could still reach Project Moon after the mode was tightened.
            var mode = AssetUpstream.ModeOf(cfg);
            var cdnBase = (cfg["AssetCdnBase"] ?? (mode == AssetMode.Cdn ? AssetFiles.DefaultCdnBase : "")).TrimEnd('/');
            var cdnMap = AssetUpstream.MapOf(cfg);
            if (mode == AssetMode.Private)
                AssetUpstream.Validate(mode, cdnBase, cdnMap, logger);

            var warmed = 0;
            foreach (var (name, rel, origin) in Targets(root))
            {
                ct.ThrowIfCancellationRequested();

                if (!AssetUpstream.Allows(mode, origin, cdnBase, cdnMap))
                {
                    logger.LogInformation(
                        "asset prefetch: {Name} 的上游 {Origin} 不在 private 模式允许的范围内，跳过", name, origin);
                    continue;
                }

                var fresh = AssetFiles.Existing(root, rel);
                if (AssetFiles.IsFresh(fresh, ttl))
                {
                    logger.LogInformation("asset prefetch: {Name} is still within the TTL, skipped", name);
                    continue;
                }

                var bytes = await AssetProxy.FetchBytesAsync(origin, rel, "", gateHeader, http, logger,
                    PerFileBudget, ct);
                if (bytes is null) continue; // FetchBytesAsync already said why

                AssetFiles.Store(root, rel, bytes,
                    IsCatalogBin(rel) ? AssetFiles.MaxCatalogBytes : AssetFiles.MaxCachedFileBytes);
                AssetFiles.Record(root, name, rel, origin);
                logger.LogInformation("asset prefetch: {Name} ready ({Bytes} B)", name, bytes.Length);
                warmed++;
            }

            logger.LogInformation("asset prefetch: {Count} file(s) warmed", warmed);
        }
        catch (OperationCanceledException)
        {
            // Shutting down: whatever was fetched stays in the cache.
        }
    }

    /// <summary>
    /// `AssetPrefetch` is `auto` by default: warm for a game launch, stay out of a dashboard-only
    /// session. `on` forces it, `off` disables it.
    /// </summary>
    private bool ShouldRun(out string reason)
    {
        var mode = (cfg["AssetPrefetch"] ?? "auto").Trim();
        var localOnly = string.Equals(cfg["AssetFetchMode"], "local", StringComparison.OrdinalIgnoreCase);
        var purpose = Environment.GetEnvironmentVariable("PORTABLELETHE_SERVER_PURPOSE")?.Trim();

        if (mode.Equals("off", StringComparison.OrdinalIgnoreCase)) { reason = "AssetPrefetch=off"; return false; }

        if (!mode.Equals("on", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(purpose, "dashboard", StringComparison.OrdinalIgnoreCase))
            {
                reason = "dashboard-only session";
                return false;
            }

            if (string.IsNullOrEmpty(purpose))
                logger.LogDebug("asset prefetch: no PORTABLELETHE_SERVER_PURPOSE, assuming a game launch");
        }

        if (localOnly) { reason = "AssetFetchMode=local"; return false; }

        if (AssetFiles.Ttl(cfg) <= TimeSpan.Zero) { reason = "AssetCacheTtlSeconds<=0"; return false; }

        reason = "enabled";
        return true;
    }

    /// <summary>
    /// What to warm, best source first:
    ///   - the catalog hash from the game's own Addressables settings, which names the current
    ///     build directory authoritatively (`m_CatalogLocations` -> `...RemoteHash`);
    ///   - then whatever the last launch actually asked for (the two patch manifests are not in
    ///     settings.json; they are recorded when the client asks for them).
    /// A machine that has never run the client yet has nothing to replay: it falls back to the
    /// settings.json entry only, and the manifests are warmed from the second launch on.
    /// </summary>
    private IEnumerable<(string Name, string Rel, string Origin)> Targets(string root)
    {
        var seenAny = false;

        if (CatalogHashFromSettings() is { } fromSettings)
        {
            seenAny = true;
            yield return (CatalogHashName, fromSettings.Rel, fromSettings.Origin);
        }

        foreach (var name in new[] { CatalogHashName, "fmod", "localize" })
        {
            if (AssetFiles.Seen(root, name) is not { } entry) continue;
            if (name == CatalogHashName && seenAny) continue;
            seenAny = true;
            yield return (name, entry.Rel, entry.Origin);
        }

        if (!seenAny)
            logger.LogInformation("asset prefetch: nothing to warm yet (no settings.json remote catalog and no previous launch)");
    }

    /// <summary>
    /// `<game>\LimbusCompany_Data\StreamingAssets\aa\settings.json` carries the remote catalog URL,
    /// build directory included. Returns it split into the proxy's (origin, relative path) shape.
    /// </summary>
    private (string Rel, string Origin)? CatalogHashFromSettings()
    {
        if (string.IsNullOrWhiteSpace(paths.GameDir)) return null;

        var file = Path.Combine(paths.GameDir, "LimbusCompany_Data", "StreamingAssets", "aa", "settings.json");
        if (!File.Exists(file)) return null;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
            if (!doc.RootElement.TryGetProperty("m_CatalogLocations", out var locations) ||
                locations.ValueKind != JsonValueKind.Array)
                return null;

            foreach (var location in locations.EnumerateArray())
            {
                if (!location.TryGetProperty("m_Keys", out var keys) || keys.ValueKind != JsonValueKind.Array)
                    continue;

                var isRemoteHash = keys.EnumerateArray().Any(k =>
                    k.ValueKind == JsonValueKind.String &&
                    string.Equals(k.GetString(), "AddressablesMainContentCatalogRemoteHash",
                        StringComparison.OrdinalIgnoreCase));
                if (!isRemoteHash) continue;

                if (!location.TryGetProperty("m_InternalId", out var internalId) ||
                    internalId.ValueKind != JsonValueKind.String ||
                    internalId.GetString() is not { Length: > 0 } url)
                    continue;

                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) continue;

                // Same rule as the request path: `private` never builds an upstream out of the
                // host the game's settings.json names - it may only replay a configured base,
                // and a bucket nobody configured yields no target at all (the loop skips nulls).
                var mode = AssetUpstream.ModeOf(cfg);
                var cdnBase = (cfg["AssetCdnBase"] ?? (mode == AssetMode.Cdn ? AssetFiles.DefaultCdnBase : "")).TrimEnd('/');
                var origin = AssetUpstream.Resolve(mode, uri.Host.ToLowerInvariant(), cdnBase, AssetUpstream.MapOf(cfg));
                if (string.IsNullOrEmpty(origin)) return null;

                return (uri.AbsolutePath.TrimStart('/'), origin);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            logger.LogDebug("asset prefetch: cannot read the game's Addressables settings: {Message}", ex.Message);
        }

        return null;
    }

    private static bool IsCatalogBin(string rel) =>
        rel.EndsWith("/catalog_S1.bin", StringComparison.OrdinalIgnoreCase) ||
        rel.EndsWith("/catalog.bin", StringComparison.OrdinalIgnoreCase);
}
