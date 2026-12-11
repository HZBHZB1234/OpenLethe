using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace OpenLethe.Server.Extraction;

/// <summary>
/// The decoded-artwork cache: where the PNGs live, and when they have to be thrown away.
///
/// The panel never asks for a refresh (see <c>artUrls</c> in app.js), so a file that outlives the
/// game content it was decoded from would be served forever, and a game update would leave the save
/// editor showing last patch's pictures with no way back short of deleting the directory by hand.
/// <see cref="EnsureFresh"/> closes that hole: the cache is stamped with the identity of its inputs
/// and wiped once per process when they changed.
/// </summary>
internal static class ArtCache
{
    /// <summary>
    /// Bumped whenever the decoding pipeline changes. The pixels may be identical while the bytes
    /// are not, and a stale file would hide the change indefinitely - the stamp makes a bump in this
    /// constant invalidate every cached picture.
    /// </summary>
    internal const string PipelineVersion = "2";

    private const string StampFileName = ".stamp";

    /// <summary>
    /// The negative cache: pictures this machine provably cannot produce (their bundle was never
    /// downloaded, or a mod invented the id). Without it every launch re-resolves the same ten
    /// pictures, which used to cost 87 s per launch (see <see cref="ArtPrewarm"/>); a miss is
    /// recorded once and skipped until the stamp says the inputs changed.
    /// </summary>
    private const string MissFileName = ".miss";

    private static readonly object Gate = new();
    private static readonly string[] Kinds = ["identities", "egos"];
    private static bool _verified;
    private static string? _verifiedStamp;

    /// <summary>Upper bound on the negative cache; the panel can ask for ~330 pictures, so 2000 is plenty.</summary>
    private const int MissLimit = 2000;

    /// <summary>Root of the cache: next to the save database, the one writable directory we own.</summary>
    public static string Root(LocalPaths paths)
    {
        var dataDir = Path.GetDirectoryName(paths.DbPath);
        return Path.Combine(string.IsNullOrEmpty(dataDir) ? paths.ContentRoot : dataDir, "art");
    }

    public static string KindDirectory(LocalPaths paths, string kind) => Path.Combine(Root(paths), kind);

    public static string FileFor(LocalPaths paths, string kind, long id, string variant) =>
        Path.Combine(KindDirectory(paths, kind), $"{id}_{variant}.png");

    /// <summary>Writes one picture, never leaving a truncated file under the real name.</summary>
    public static void Write(LocalPaths paths, string kind, long id, string variant, byte[] png)
    {
        var path = FileFor(paths, kind, id, variant);
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            File.WriteAllBytes(temp, png);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            throw;
        }
    }

    /// <summary>
    /// Verifies - once per process - that the cached pictures belong to the content on this machine,
    /// and wipes them when they do not. Cheap after the first call: the stamp is a few strings.
    /// Returns the stamp that is now in effect, which is also the identity the negative cache
    /// (<see cref="LoadMisses"/>) is keyed by.
    /// </summary>
    public static string EnsureFresh(LocalPaths paths, ILogger? log = null)
    {
        lock (Gate)
        {
            if (_verified) return _verifiedStamp ??= Stamp(paths);

            var root = Root(paths);
            var stampPath = Path.Combine(root, StampFileName);

            string expected;
            try
            {
                expected = Stamp(paths);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log?.LogDebug("artwork cache: cannot read the catalog stamps ({Message}); keeping the cache",
                    ex.Message);
                _verified = true;
                return _verifiedStamp = "";
            }

            _verified = true;
            _verifiedStamp = expected;

            string? previous = null;
            try
            {
                if (File.Exists(stampPath)) previous = File.ReadAllText(stampPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log?.LogDebug("artwork cache: cannot read its stamp ({Message}); treating it as stale", ex.Message);
            }

            if (previous == expected) return expected;

            try
            {
                foreach (var kind in Kinds)
                {
                    var directory = Path.Combine(root, kind);
                    if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
                }

                // The negative cache belongs to the old inputs: whatever was unreachable then may be
                // reachable now (a game update ships new bundles, a mod was installed).
                try { File.Delete(Path.Combine(root, MissFileName)); } catch (IOException) { } catch (UnauthorizedAccessException) { }

                Directory.CreateDirectory(root);
                File.WriteAllText(stampPath, expected);

                log?.LogInformation("artwork cache: {Reason}, cleared '{Dir}'",
                    previous is null ? "no stamp yet" : "the game content changed", root);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A cache that cannot be cleared only costs stale pictures, never a failed request.
                log?.LogWarning("artwork cache: could not clear '{Dir}': {Message}", root, ex.Message);
            }

            return expected;
        }
    }

    // ---------------------------------------------------------------- negative cache

    /// <summary>Key of one picture in the negative cache: <c>identities/10101_normal</c>.</summary>
    public static string MissKey(string kind, long id, string variant) => $"{kind}/{id}_{variant}";

    /// <summary>
    /// The pictures this machine could not produce last time. Empty when the file is missing,
    /// unreadable, or stamped with different inputs (then everything is worth one more attempt).
    /// </summary>
    public static HashSet<string> LoadMisses(LocalPaths paths, string stamp)
    {
        var misses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var path = Path.Combine(Root(paths), MissFileName);
        if (!File.Exists(path)) return misses;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return misses;
            if (!doc.RootElement.TryGetProperty("stamp", out var stamped) ||
                stamped.ValueKind != JsonValueKind.String ||
                !string.Equals(stamped.GetString(), stamp, StringComparison.Ordinal))
                return misses;

            if (doc.RootElement.TryGetProperty("entries", out var entries) &&
                entries.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in entries.EnumerateArray())
                    if (entry.ValueKind == JsonValueKind.String && entry.GetString() is { Length: > 0 } key)
                        misses.Add(key);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return misses;
    }

    /// <summary>
    /// Writes the negative cache. Bounded, and skipped when nothing changed: the file is tiny, but a
    /// prewarm that runs on every launch must not rewrite state for no reason.
    /// </summary>
    public static void SaveMisses(LocalPaths paths, string stamp, IEnumerable<string> keys)
    {
        var wanted = keys.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(k => k, StringComparer.Ordinal).ToList();
        if (wanted.Count > MissLimit) wanted = wanted.Take(MissLimit).ToList();

        var root = Root(paths);
        var path = Path.Combine(root, MissFileName);
        var body = JsonSerializer.Serialize(new { stamp, entries = wanted });

        try
        {
            if (File.Exists(path) && File.ReadAllText(path) == body) return;

            Directory.CreateDirectory(root);
            var temp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
            File.WriteAllText(temp, body);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Losing the negative cache only costs the next launch its re-scan.
        }
    }

    /// <summary>
    /// Drops one picture from the negative cache, so a deliberate retry (the dashboard's
    /// `?refresh=1`, or the panel's own retry in `local` mode) really re-attempts it.
    /// </summary>
    public static void ForgetMiss(LocalPaths paths, string kind, long id, string variant)
    {
        var path = Path.Combine(Root(paths), MissFileName);
        if (!File.Exists(path)) return;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            if (!doc.RootElement.TryGetProperty("stamp", out var stamped) ||
                stamped.ValueKind != JsonValueKind.String || stamped.GetString() is not { } stamp)
                return;

            var key = MissKey(kind, id, variant);
            var kept = new List<string>();
            if (doc.RootElement.TryGetProperty("entries", out var entries) &&
                entries.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in entries.EnumerateArray())
                    if (entry.ValueKind == JsonValueKind.String && entry.GetString() is { } value &&
                        !string.Equals(value, key, StringComparison.OrdinalIgnoreCase))
                        kept.Add(value);
            }

            SaveMisses(paths, stamp, kept);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Test hook: forget that the cache was verified. The real process verifies exactly once, which
    /// is what keeps the check free; a test that wants to run it twice has to say so.
    /// </summary>
    internal static void ResetVerificationForTests()
    {
        lock (Gate)
        {
            _verified = false;
            _verifiedStamp = null;
        }
    }

    /// <summary>
    /// The identity of everything a cached picture was derived from: the pipeline version and both
    /// catalogs the artwork path reads (size + write time). Catalog files are rewritten whenever the
    /// game ships new content, which is exactly when a cached PNG stops matching its bundle. The
    /// missing-catalog case is part of the stamp too - a first launch that later downloads one must
    /// not keep serving the pictures decoded from the bundled catalog.
    /// </summary>
    internal static string Stamp(LocalPaths paths)
    {
        var stamp = new StringBuilder();
        stamp.Append("pipeline=").Append(PipelineVersion);

        foreach (var catalog in CatalogCandidates(paths))
        {
            var info = new FileInfo(catalog);
            bool exists = info.Exists;
            stamp.Append('\n')
                .Append(catalog).Append('|')
                .Append(exists ? info.Length : -1).Append('|')
                .Append(exists ? info.LastWriteTimeUtc.Ticks : 0);
        }

        // Mod-supplied pictures (a custom identity's card art) are inputs too: installing, removing
        // or overwriting a mod has to invalidate whatever was cached from it. Empty without mods.
        stamp.Append("\nmods=").Append(ModContent.Stamp(paths));

        return stamp.ToString();
    }

    /// <summary>
    /// The same two catalog files <c>UnityContentLocator</c> resolves keys against, in the same
    /// order: the client's downloaded catalog first, the Steam install's copy second.
    /// </summary>
    private static IEnumerable<string> CatalogCandidates(LocalPaths paths)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(userProfile))
        {
            yield return Path.Combine(userProfile, "AppData", "LocalLow", "ProjectMoon", "LimbusCompany",
                "com.unity.addressables", "catalog_S1.bin");
        }

        if (!string.IsNullOrWhiteSpace(paths.GameDir))
        {
            yield return Path.Combine(paths.GameDir, "LimbusCompany_Data", "StreamingAssets", "aa", "catalog.bin");
        }
    }
}
