using System.Text.Json;

namespace OpenLethe.Server.Handlers;

/// The small files the client re-asks for on **every** launch: the two Addressables catalogs
/// (`catalog_S1.hash`, `catalog_S1.bin`) and the two patch manifests (`FmodPatchInfo.json`,
/// `LocalizePatchInfo.json`). Measured on this machine, one CDN round trip costs 1.2-3.3 s (the
/// catalog bin 7.3 s), and a single launch asks for them two to three times each - several seconds
/// of the "Starting Game" loading page, spent on files that had not changed.
///
/// So they are kept under `state/aacache` like the rest of the offline cache, with a freshness
/// window: a copy younger than `AssetCacheTtlSeconds` (default 600) is served without touching the
/// network. The cached file's own write time *is* the fetch time (every write goes through
/// <see cref="Store"/>, temp file then rename), so no side-car timestamp is needed.
///
/// Why a TTL is safe for a content check: the build directory (`s20261210_...`) is baked into the
/// *client*, so a content update arrives as a new path - a new cache key - and can never be hidden
/// by a stale copy. What the window can hide is only a re-upload inside the same build directory,
/// for at most the TTL.
///
/// A copy this process fetched itself is served for the rest of the launch even once the window has
/// run out. The prefetcher's entire job is to have these files ready *before* the client asks, and a
/// player who takes ten minutes on the title screen must not turn that work into a second round trip
/// (measured 2026-12-12: prefetch at 10:02, the client asked for the two manifests at 10:14:35 /
/// 10:14:39, the 600 s window had just expired, and the login page paid the CDN again). The window
/// still bounds every copy an *earlier* process left behind, which is what it was for.
internal static class AssetFiles
{
    internal const string DefaultCdnBase = "https://download.limbuscompanycdn.org";

    /// <summary>
    /// The CDN is gated: without this header every path answers 403, and the value is checked
    /// exactly (not merely "present"). It is the same value Lethe fetches from its own server,
    /// so a rotation means this default has to be updated - hence the config override and the
    /// hint in the 403 log line.
    /// </summary>
    internal const string CdnGateHeader = "X-Requested-With";

    internal const string DefaultCdnHeaderValue = "this_is_header_value";

    /// <summary>
    /// Largest non-catalog response kept for the offline cache. The patch manifests are a few
    /// hundred kilobytes; the limit exists so a stray multi-megabyte "data patch" file is proxied
    /// instead of copied into the state directory.
    /// </summary>
    internal const long MaxCachedFileBytes = 4 * 1024 * 1024;

    /// <summary>`catalog_S1.bin` is ~6.26 MB, i.e. above <see cref="MaxCachedFileBytes"/> on purpose of its own.</summary>
    internal const long MaxCatalogBytes = 32 * 1024 * 1024;

    /// <summary>Default freshness window in seconds; 0 or negative restores "ask the CDN every time".</summary>
    internal const double DefaultTtlSeconds = 600;

    private const string LastSeenFileName = "last-seen.json";

    private static readonly object Gate = new();

    // ---------------------------------------------------------------- TTL and location

    internal static TimeSpan Ttl(IConfiguration cfg)
    {
        var seconds = cfg.GetValue("AssetCacheTtlSeconds", DefaultTtlSeconds);
        return seconds > 0 ? TimeSpan.FromSeconds(seconds) : TimeSpan.Zero;
    }

    /// <summary>
    /// The moment this process started touching the cache, minus a second of slack for filesystem
    /// timestamp granularity (a file written in the same tick can otherwise sort before it). Every
    /// write goes through <see cref="Store"/>, which cannot run before this initializer, so
    /// "mtime &gt;= LaunchStartUtc" means "this server wrote it during this launch".
    ///
    /// No process-creation timestamp on purpose: `Process.StartTime` throws on hosts that refuse the
    /// query, and a static initializer that throws would take the whole cache down with it.
    /// </summary>
    private static readonly DateTime LaunchStartUtc = DateTime.UtcNow.AddSeconds(-1);

    /// <summary>True for a cache file this process wrote, i.e. one armed during this launch.</summary>
    internal static bool WrittenByThisLaunch(string? path) =>
        !string.IsNullOrEmpty(path) && File.Exists(path) &&
        File.GetLastWriteTimeUtc(path) >= LaunchStartUtc;

    /// <summary>
    /// True when the copy may answer the request: written by this launch (see the class comment) or
    /// fetched less than <paramref name="ttl"/> ago. A zero/negative TTL still means "ask the CDN
    /// every time" - the prefetcher does not run in that mode, so nothing gets armed either.
    /// </summary>
    internal static bool IsFresh(string? path, TimeSpan ttl)
    {
        if (ttl <= TimeSpan.Zero || string.IsNullOrEmpty(path) || !File.Exists(path)) return false;

        return WrittenByThisLaunch(path)
            || DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < ttl;
    }

    /// <summary>
    /// Where small non-bundle responses are kept for offline launches. The launcher sets
    /// PORTABLELETHE_ROOT, and its `state` directory survives server package updates; without
    /// that variable the cache sits next to the server.
    /// </summary>
    internal static string ResolveRoot(IConfiguration cfg, LocalPaths paths)
    {
        var configured = cfg["AssetCacheDir"];
        if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured);

        var frameworkRoot = Environment.GetEnvironmentVariable("PORTABLELETHE_ROOT");
        if (!string.IsNullOrWhiteSpace(frameworkRoot))
            return Path.GetFullPath(Path.Combine(frameworkRoot, "state", "aacache"));

        return Path.GetFullPath(Path.Combine(paths.ContentRoot, "aacache"));
    }

    /// <summary>The cached path for a request path, or null when it would escape the cache root.</summary>
    internal static string? PathFor(string cacheRoot, string rel)
    {
        // rel is already traversal-checked by the caller; the prefix check is a second line of
        // defence so no URL shape can write outside the cache.
        var root = Path.GetFullPath(cacheRoot);
        var full = Path.GetFullPath(Path.Combine(root, "files", rel.Replace('/', Path.DirectorySeparatorChar)));
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;

        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    /// <summary>The cached file for a request path when it exists, else null.</summary>
    internal static string? Existing(string cacheRoot, string rel)
    {
        var path = PathFor(cacheRoot, rel);
        return path is not null && File.Exists(path) ? path : null;
    }

    internal static void Store(string cacheRoot, string rel, byte[] bytes, long maxBytes = MaxCachedFileBytes)
    {
        if (bytes.LongLength > maxBytes) return;

        var full = PathFor(cacheRoot, rel);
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

    /// <summary>
    /// Remembers the relative path (and bucket) of a file the client asked for, so the startup
    /// prefetcher can warm it before the client does. Three entries, a few hundred bytes.
    ///
    /// `catalog_S1.hash` / `catalog_S1.bin` are recorded too, but the prefetcher prefers the game's
    /// own Addressables settings when it can (that carries the build directory authoritatively); the
    /// record is what keeps a machine with no settings.json - or an unusual install - warm.
    ///
    /// Read-modify-write on a ~300 byte file, a handful of times per launch: no in-memory copy, so
    /// two servers on one cache directory (and a test suite) cannot disagree with each other.
    /// </summary>
    internal static void Record(string cacheRoot, string name, string rel, string origin)
    {
        lock (Gate)
        {
            var entries = Read(cacheRoot);
            if (entries.TryGetValue(name, out var known) && known.Rel == rel && known.Origin == origin) return;

            entries[name] = (rel, origin);
            Write(cacheRoot, entries);
        }
    }

    internal static (string Rel, string Origin)? Seen(string cacheRoot, string name)
    {
        lock (Gate)
        {
            return Read(cacheRoot).TryGetValue(name, out var entry) ? entry : null;
        }
    }

    private static string LastSeenPath(string cacheRoot) => Path.Combine(cacheRoot, LastSeenFileName);

    private static Dictionary<string, (string Rel, string Origin)> Read(string cacheRoot)
    {
        var entries = new Dictionary<string, (string Rel, string Origin)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var path = LastSeenPath(cacheRoot);
            if (!File.Exists(path)) return entries;

            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return entries;

            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.Object) continue;
                if (!property.Value.TryGetProperty("rel", out var rel) || rel.ValueKind != JsonValueKind.String) continue;
                if (!property.Value.TryGetProperty("origin", out var origin) || origin.ValueKind != JsonValueKind.String) continue;
                if (rel.GetString() is not { Length: > 0 } relText || origin.GetString() is not { Length: > 0 } originText)
                    continue;

                entries[property.Name] = (relText, originText);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // A corrupt record only costs the next launch its prefetch.
        }

        return entries;
    }

    private static void Write(string cacheRoot, Dictionary<string, (string Rel, string Origin)> entries)
    {
        try
        {
            var payload = entries.ToDictionary(
                pair => pair.Key,
                pair => new { rel = pair.Value.Rel, origin = pair.Value.Origin },
                StringComparer.OrdinalIgnoreCase);

            Directory.CreateDirectory(cacheRoot);
            var path = LastSeenPath(cacheRoot);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(payload));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Same story: the prefetch is an optimisation, never a dependency.
        }
    }

    /// <summary>Test hook: drop the record.</summary>
    internal static void ResetForTests(string? cacheRoot = null)
    {
        lock (Gate)
        {
            if (cacheRoot is null) return;
            try { File.Delete(LastSeenPath(cacheRoot)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
