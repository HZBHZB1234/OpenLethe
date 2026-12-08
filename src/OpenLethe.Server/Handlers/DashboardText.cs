using System.Collections.Concurrent;
using System.Text.Json;

namespace OpenLethe.Server.Handlers;

/// Where the save editor's display text comes from.
///
/// Two kinds of source, both already on the player's disk - nothing is downloaded:
///
///   official: the client's own localisation, per language
///             &lt;game&gt;/LimbusCompany_Data/Assets/Resources_moved/Localize/{en,jp,kr}/
///             (StaticDataBootstrap also mirrors these into &lt;static&gt;/Localize/{en,jp,kr}, which
///             is the fallback when the game directory is not configured)
///   lang set: community translation packs the player installed
///             &lt;game&gt;/LimbusCompany_Data/lang/&lt;set&gt;/
///
/// The two differ only in file naming: official tables are prefixed (EN_Personalities.json), lang
/// sets write Personalities.json. Both are { "dataList": [ ... ] } documents.
///
/// The active lang set is whatever the player's launcher config points at
/// (&lt;game&gt;/LimbusCompany_Data/lang/config.json), which is the default the panel offers.
public static class DashboardText
{
    public sealed record Source(string Id, string Label, string Kind, string Directory, string Prefix);

    /// { "id", "title", "name" } - the identity name table.
    public sealed class PersonalityRow
    {
        public long id;
        public string title = "";
        public string name = "";
    }

    /// { "id", "name" } - E.G.O and item name tables.
    public sealed class NameRow
    {
        public long id;
        public string name = "";
    }

    private static readonly JsonSerializerOptions Options = new() { IncludeFields = true };

    private static readonly (string Id, string Label, string Prefix)[] Official =
    [
        ("en", "English", "EN_"),
        ("jp", "日本語", "JP_"),
        ("kr", "한국어", "KR_"),
    ];

    /// Sources are discovered once per process: an installed pack only appears after a restart,
    /// which is also when the client reloads it. Keyed by both roots, because the mirrored
    /// localisation under the static-data directory is a source too (and tests vary both).
    private static readonly ConcurrentDictionary<string, Source[]> SourceCache = new(StringComparer.OrdinalIgnoreCase);

    /// Parsed tables, keyed by path + write time so an edited pack is picked up on the next call.
    private static readonly ConcurrentDictionary<string, (long Stamp, object Rows)> TableCache = new(StringComparer.OrdinalIgnoreCase);

    // --- discovery -------------------------------------------------------------

    public static IReadOnlyList<Source> Sources(LocalPaths paths) =>
        SourceCache.GetOrAdd(Key(paths), _ => Discover(paths));

    private static string Key(LocalPaths paths) => (paths.GameDir ?? "") + "|" + (paths.StaticDataDir ?? "");

    private static Source[] Discover(LocalPaths paths)
    {
        var sources = new List<Source>();

        foreach (var (id, label, prefix) in Official)
        {
            var dir = OfficialDir(paths, id);
            if (dir is not null) sources.Add(new Source(id, label, "official", dir, prefix));
        }

        var langRoot = LangRoot(paths);
        if (langRoot is not null)
        {
            foreach (var dir in Directory.EnumerateDirectories(langRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(dir);
                // "Temp" and friends are the client's scratch space, not a translation.
                if (name.Equals("Temp", StringComparison.OrdinalIgnoreCase)) continue;
                // Only directories that actually carry a name table are offered. The game keeps
                // other trees next to the packs (TextAsset holds the raw static tables), and a
                // language entry that cannot name a single identity is a dead option in the UI.
                if (!HasPersonalities(dir)) continue;
                sources.Add(new Source(name, name, "lang", dir, ""));
            }
        }

        return sources.ToArray();
    }

    private static bool HasPersonalities(string dir)
    {
        try
        {
            return Directory.EnumerateFiles(dir, "*.json", SearchOption.AllDirectories).Any(file =>
            {
                var leaf = Path.GetFileName(file);
                // "Personalities.json" or "EN_Personalities.json" - not
                // "unlockcode-affected-personalities.json", which a bare suffix test would accept.
                return leaf.Equals("Personalities.json", StringComparison.OrdinalIgnoreCase)
                       || leaf.EndsWith("_Personalities.json", StringComparison.OrdinalIgnoreCase);
            });
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// Never null: an unknown language, or a machine with no localisation at all, resolves to an
    /// empty source so the routes answer with empty tables instead of erroring.
    public static Source Find(LocalPaths paths, string? id)
    {
        var sources = Sources(paths);
        var wanted = id?.Trim();
        return sources.FirstOrDefault(s => !string.IsNullOrEmpty(wanted) && s.Id.Equals(wanted, StringComparison.OrdinalIgnoreCase))
               ?? sources.FirstOrDefault(s => s.Id.Equals("en", StringComparison.OrdinalIgnoreCase))
               ?? sources.FirstOrDefault()
               ?? new Source(wanted ?? "en", wanted ?? "en", "official", "", "EN_");
    }

    /// The player's configured language set, so the panel opens in the language the game runs in.
    public static string DefaultId(LocalPaths paths)
    {
        var langRoot = LangRoot(paths);
        if (langRoot is not null)
        {
            try
            {
                var config = Path.Combine(langRoot, "config.json");
                if (File.Exists(config))
                {
                    using var stream = File.OpenRead(config);
                    using var doc = JsonDocument.Parse(stream);
                    if (doc.RootElement.TryGetProperty("lang", out var lang)
                        && lang.ValueKind == JsonValueKind.String)
                    {
                        var value = lang.GetString();
                        if (!string.IsNullOrWhiteSpace(value)
                            && Sources(paths).Any(s => s.Id.Equals(value, StringComparison.OrdinalIgnoreCase)))
                            return value;
                    }
                }
            }
            catch (JsonException) { }
            catch (IOException) { }
        }

        var sources = Sources(paths);
        var english = sources.FirstOrDefault(s => s.Id.Equals("en", StringComparison.OrdinalIgnoreCase));
        return english?.Id ?? sources.FirstOrDefault()?.Id ?? "en";
    }

    // --- tables ----------------------------------------------------------------

    public static List<PersonalityRow> Personalities(Source source) => Read<PersonalityRow>(source, "Personalities");

    public static List<NameRow> Egos(Source source) => Read<NameRow>(source, "Egos");

    /// Every Items*.json in the source, flattened: the base table plus the per-season addenda.
    public static List<NameRow> Items(Source source) => ReadMany<NameRow>(source, "Items");

    /// sinner_id -> display name, taken from the identity table itself, so it follows the language
    /// instead of the Latin names hard-coded in the server.
    public static Dictionary<long, string> SinnerNames(IEnumerable<PersonalityRow> personalities)
    {
        var names = new Dictionary<long, string>();
        foreach (var row in personalities)
        {
            var sinnerId = (row.id / 100) % 100;
            if (names.ContainsKey(sinnerId) || string.IsNullOrWhiteSpace(row.name)) continue;
            names[sinnerId] = row.name;
        }
        return names;
    }

    private static List<T> Read<T>(Source source, string table) where T : class
    {
        // The empty source Find() hands back when a machine has no localisation at all.
        if (string.IsNullOrEmpty(source.Directory) || !Directory.Exists(source.Directory)) return [];

        foreach (var candidate in new[] { source.Prefix + table + ".json", table + ".json" })
        {
            var path = Path.Combine(source.Directory, candidate);
            if (File.Exists(path)) return Parse<T>(path);
        }

        // Some packs keep the tables one level down; match on the file name only.
        foreach (var file in Directory.EnumerateFiles(source.Directory, "*.json", SearchOption.AllDirectories))
        {
            var leaf = Path.GetFileName(file);
            if (!leaf.Equals(table + ".json", StringComparison.OrdinalIgnoreCase)
                && !leaf.Equals(source.Prefix + table + ".json", StringComparison.OrdinalIgnoreCase))
                continue;
            return Parse<T>(file);
        }

        return [];
    }

    private static List<T> ReadMany<T>(Source source, string prefix) where T : class
    {
        var result = new List<T>();
        if (string.IsNullOrEmpty(source.Directory) || !Directory.Exists(source.Directory)) return result;

        var wanted = prefix + ".json";
        foreach (var file in Directory.EnumerateFiles(source.Directory, "*.json", SearchOption.AllDirectories)
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var leaf = Path.GetFileName(file);
            var bare = source.Prefix.Length > 0 && leaf.StartsWith(source.Prefix, StringComparison.OrdinalIgnoreCase)
                ? leaf[source.Prefix.Length..]
                : leaf;

            // Items.json and its per-season siblings (Items-a1c6.json, Items-egoFifth.json, ...).
            if (!bare.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (bare.Length != wanted.Length && bare[prefix.Length] != '-') continue;

            result.AddRange(Parse<T>(file));
        }

        return result;
    }

    private static List<T> Parse<T>(string path) where T : class
    {
        var info = new FileInfo(path);
        var stamp = info.Exists ? info.LastWriteTimeUtc.Ticks : 0;
        var key = path + "|" + stamp;

        if (TableCache.TryGetValue(key, out var cached) && cached.Rows is List<T> hit) return hit;

        var rows = new List<T>();
        try
        {
            using var stream = File.OpenRead(path);
            var doc = JsonSerializer.Deserialize<DataList<T>>(stream, Options);
            if (doc?.dataList is not null) rows.AddRange(doc.dataList);
        }
        catch (JsonException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        TableCache[key] = (stamp, rows);
        return rows;
    }

    private sealed class DataList<T>
    {
        // A property rather than a field: the serializer fills it either way, and a field that only
        // ever gets written by reflection reads as "never assigned" to the compiler.
        public List<T>? dataList { get; set; }
    }

    // --- paths -----------------------------------------------------------------

    private static string? OfficialDir(LocalPaths paths, string lang)
    {
        var moved = ResourcesMoved(paths);
        if (moved is not null)
        {
            var dir = Path.Combine(moved, "Localize", lang);
            if (Directory.Exists(dir)) return dir;
        }

        // Fall back to the copy StaticDataBootstrap mirrors into the static-data root.
        var mirrored = Path.Combine(paths.StaticDataDir, "Localize", lang);
        return Directory.Exists(mirrored) ? mirrored : null;
    }

    private static string? ResourcesMoved(LocalPaths paths)
    {
        if (string.IsNullOrWhiteSpace(paths.GameDir)) return null;
        var moved = Path.Combine(paths.GameDir, "LimbusCompany_Data", "Assets", "Resources_moved");
        return Directory.Exists(moved) ? moved : null;
    }

    private static string? LangRoot(LocalPaths paths)
    {
        if (string.IsNullOrWhiteSpace(paths.GameDir)) return null;
        var dir = Path.Combine(paths.GameDir, "LimbusCompany_Data", "lang");
        return Directory.Exists(dir) ? dir : null;
    }
}
