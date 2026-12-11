using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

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
    public static string DefaultId(LocalPaths paths) => Default(paths).Id;

    /// <summary>
    /// The default text language plus where it came from - the panel offers the same list either way,
    /// but "config" is the game's own choice, "english" is the fallback when that set is not installed
    /// (or there is no config at all), "first" means not even English was found, and "none" means this
    /// machine has no localisation whatsoever.
    /// </summary>
    public static (string Id, string Source) Default(LocalPaths paths)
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
                            return (value, "config");
                    }
                }
            }
            catch (JsonException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        var sources = Sources(paths);
        var english = sources.FirstOrDefault(s => s.Id.Equals("en", StringComparison.OrdinalIgnoreCase));
        if (english is not null) return (english.Id, "english");

        var first = sources.FirstOrDefault();
        return first is not null ? (first.Id, "first") : ("en", "none");
    }

    // --- interface language -----------------------------------------------------

    /// <summary>
    /// The language the panel's own wording is in - a separate choice from the text language, because
    /// the copy exists in Chinese and English only.
    ///
    /// Resolution, in order: the framework's launcher.json "Language" when it names a concrete tag;
    /// the system UI language when it says "auto" (the documented default) or the file is absent; and
    /// English when that is not Chinese. The server is started by the launcher, so
    /// CultureInfo.CurrentUICulture carries the same value the native start page resolves - both come
    /// from GetUserDefaultUILanguage. Before this, the panel simply assumed Chinese.
    /// </summary>
    public static (string Id, string Source) UiDefault(LocalPaths paths)
    {
        var configured = LauncherLanguage(paths);
        if (!string.IsNullOrWhiteSpace(configured)
            && !configured.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return (UiIdFor(configured), "launcher");

        var culture = CultureInfo.CurrentUICulture;
        var tag = culture.Name.Length > 0 ? culture.Name : culture.TwoLetterISOLanguageName;
        return (UiIdFor(tag), string.IsNullOrWhiteSpace(configured) ? "system" : "auto");
    }

    /// "zh", "zh-CN", "zh-Hans", "zh-Hant" -> "zh"; anything else -> "en". The panel ships two.
    internal static string UiIdFor(string? tag) =>
        (tag ?? "").Trim().StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh" : "en";

    /// <summary>
    /// The "Language" key of the framework's launcher.json, or null when there is none.
    ///
    /// The file is not beside the server in a real install: the install is flat, so the server runs
    /// from &lt;game&gt;\PortableLethe\server\ while launcher.json sits one level up. The framework
    /// hands us its own root as PORTABLELETHE_ROOT, which is the authoritative answer; the other
    /// candidates cover a hand-started process and a checkout. A file that exists but does not parse
    /// is skipped rather than fatal - this is one setting, not the launch.
    /// </summary>
    internal static string? LauncherLanguage(LocalPaths paths)
    {
        foreach (var directory in LauncherRoots(paths))
        {
            try
            {
                var file = Path.Combine(directory, "launcher.json");
                if (!File.Exists(file)) continue;

                using var stream = File.OpenRead(file);
                using var doc = JsonDocument.Parse(stream);
                if (doc.RootElement.TryGetProperty("Language", out var lang)
                    && lang.ValueKind == JsonValueKind.String)
                {
                    var value = lang.GetString();
                    if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
                }
            }
            catch (JsonException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
        }

        return null;
    }

    /// Where launcher.json may live, most authoritative first.
    private static IEnumerable<string> LauncherRoots(LocalPaths paths)
    {
        if (!string.IsNullOrWhiteSpace(paths.FrameworkRoot)) yield return paths.FrameworkRoot!;

        if (!string.IsNullOrWhiteSpace(paths.ContentRoot))
        {
            yield return paths.ContentRoot;

            // The flat install: <root>\server\OpenLethe.Server.exe with launcher.json in <root>.
            if (Path.GetDirectoryName(Path.GetFullPath(paths.ContentRoot)) is { Length: > 0 } parent)
                yield return parent;
        }

        if (!string.IsNullOrWhiteSpace(paths.GameDir))
            yield return Path.Combine(paths.GameDir, "PortableLethe");
    }

    // --- tables ----------------------------------------------------------------

    /// Every Personality* row of the source, addenda included. ReadMany rather than Read because the
    /// client keeps shipping identities in a seasonal sibling ("Personalities-x1p1c1.json") that the
    /// base table never contains - the same shape Items has had all along.
    public static List<PersonalityRow> Personalities(Source source) => ReadMany<PersonalityRow>(source, "Personalities");

    /// Every Ego* row of the source, addenda included ("Egos-a1c9p3.json" holds the Battle Cinematic
    /// E.G.O, which the base table does not list).
    public static List<NameRow> Egos(Source source) => ReadMany<NameRow>(source, "Egos");

    /// Every Items*.json in the source, flattened: the base table plus the per-season addenda.
    public static List<NameRow> Items(Source source) => ReadMany<NameRow>(source, "Items");

    /// <summary>
    /// The source's identities plus any id only the official English table names.
    ///
    /// A translation pack and the game it translates are separate downloads, so the pack routinely
    /// lags a banner behind: with LLC_zh-CN selected, 10516 (Heishou Pack) and 11018 (Night Drifter)
    /// are owned but unnamed, and their cards print a bare number. Falling back per id - not per file
    /// - keeps the pack's wording everywhere it exists.
    /// </summary>
    public static List<PersonalityRow> PersonalitiesMerged(LocalPaths paths, Source source)
    {
        var rows = Personalities(source);
        var english = EnglishSource(paths, source);
        if (english is null) return rows;

        var known = rows.Select(row => row.id).ToHashSet();
        rows.AddRange(Personalities(english).Where(row => known.Add(row.id)));
        return rows;
    }

    /// The same per-id English fallback for the E.G.O name table (20811 is in the client's own table
    /// but in no Chinese pack on this machine).
    public static List<NameRow> EgosMerged(LocalPaths paths, Source source)
    {
        var rows = Egos(source);
        var english = EnglishSource(paths, source);
        if (english is null) return rows;

        var known = rows.Select(row => row.id).ToHashSet();
        rows.AddRange(Egos(english).Where(row => known.Add(row.id)));
        return rows;
    }

    /// The official English source, unless that is already the one being read.
    private static Source? EnglishSource(LocalPaths paths, Source source) =>
        source.Id.Equals("en", StringComparison.OrdinalIgnoreCase)
            ? null
            : Sources(paths).FirstOrDefault(s => s.Id.Equals("en", StringComparison.OrdinalIgnoreCase));

    /// A shipped identity id -> its sinner: 10101 -> 1. Custom identities carry an explicit
    /// characterId instead (their ids are six or seven digits), so this only sees shipped ids.
    public static long SinnerOfIdentity(long id) => (id / 100) % 100;

    /// <summary>
    /// An E.G.O id -> its sinner: 20101 -> 1, and 201011 -> 1 as well.
    ///
    /// The six-digit ids (Battle Cinematic E.G.O) are one digit wider than the five-digit ones, so a
    /// fixed /100 divisor reads 201011 as Sinclair(10), 203011 as sinner 30 and 205011 as 50 - i.e.
    /// the wrong tab, or none at all. The divisor follows the magnitude of the id instead, which is
    /// what the client does too.
    /// </summary>
    public static long SinnerOfEgo(long id)
    {
        var divisor = 100L;
        while (id / divisor >= 1000) divisor *= 10;
        return (id / divisor) % 100;
    }

    /// <summary>
    /// Unity rich text ("&lt;color=#9ea77d&gt;&lt;link="Kal'tsit"&gt;凯尔希&lt;/color&gt;&lt;/link&gt;")
    /// is markup for the client's own text renderer, and mod authors use it freely. The panel prints
    /// plain text, so the tags have to go - otherwise the card shows them literally.
    /// </summary>
    public static string StripMarkup(string? text) =>
        string.IsNullOrEmpty(text) ? "" : Markup.Replace(text, "").Trim();

    private static readonly Regex Markup = new("<[^>]*>", RegexOptions.Compiled);

    /// sinner_id -> display name, taken from the identity table itself, so it follows the language
    /// instead of the Latin names hard-coded in the server.
    public static Dictionary<long, string> SinnerNames(IEnumerable<PersonalityRow> personalities)
    {
        var names = new Dictionary<long, string>();
        foreach (var row in personalities)
        {
            var sinnerId = SinnerOfIdentity(row.id);
            if (names.ContainsKey(sinnerId) || string.IsNullOrWhiteSpace(row.name)) continue;
            names[sinnerId] = row.name;
        }
        return names;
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
