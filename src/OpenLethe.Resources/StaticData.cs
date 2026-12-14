using System.Text.Json;

namespace OpenLethe.Resources;

/// Reads the game's static-data tables from the LOCAL MACHINE, never from resources embedded
/// in this assembly (port of Rust models/src/resources.rs get_static_data<T>, with the source
/// moved from rust_embed to a directory).
///
/// Layout under the configured root (STATIC_DATA_DIR, default &lt;content root&gt;/static), as
/// produced by PortableLethe.UnityData.StaticDataExtractor:
///
///   &lt;root&gt;/StaticData/static-data/&lt;table&gt;/*.json    one file per table row set
///   &lt;root&gt;/Localize/en/*.json                       the client's English localize tables
///
/// Every file in a table folder is { "list": [ T, ... ] }; a folder's files are flattened
/// into one list. A folder is relative to the StaticData root. Until Initialize runs (or when
/// the directory is missing - the server logs that and keeps starting) every lookup is empty.
public static class StaticData
{
    private static readonly JsonSerializerOptions Options = new()
    {
        IncludeFields = true,
    };

    private static readonly object Gate = new();

    private static string? _dataRoot;
    private static string? _localizeRoot;
    private static string[]? _dataFiles;
    private static string[]? _localizeFiles;

    /// Flat-layout grouping: table name -> the files the extractor wrote for it. Built once.
    private static readonly object FlatGate = new();
    private static Dictionary<string, string[]>? _flatTables;

    /// True once Initialize has been called successfully.
    public static bool IsInitialized { get; private set; }

    /// The configured root, or null before Initialize.
    public static string? Root { get; private set; }

    /// How many table JSON files the current root holds (0 = nothing extracted yet).
    public static int DataFileCount => DataFiles.Length;

    /// How many localize JSON files the current root holds.
    public static int LocalizeFileCount => LocalizeFiles.Length;

    /// Points the reader at a static-data root. Safe to call again (e.g. after the extractor
    /// ran) - the file index is rebuilt. A root that does not exist is not an error here: the
    /// server logs it and keeps running with empty tables.
    public static void Initialize(string root)
    {
        lock (Gate)
        {
            Root = Path.GetFullPath(root);
            // Tolerate both "root contains StaticData/" (the extractor's layout) and
            // "root IS the StaticData tree" (a hand-staged directory).
            var data = Path.Combine(Root, "StaticData");
            _dataRoot = Directory.Exists(data) ? data : Root;
            var localize = Path.Combine(Root, "Localize");
            _localizeRoot = Directory.Exists(localize) ? localize : Path.Combine(Root, "Localize");
            _dataFiles = null;
            _localizeFiles = null;
            lock (FlatGate) _flatTables = null;
            IsInitialized = true;
        }
    }

    public static List<T> GetList<T>(string folder)
    {
        var result = new List<T>();

        foreach (var rel in FilesIn(folder))
        {
            if (!rel.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;

            var doc = ReadJson<ValList<T>>(Path.Combine(DataRoot, rel));
            if (doc?.list is not null) result.AddRange(doc.list);
        }
        return result;
    }

    /// Every indexed data file, relative to the data root and '/'-separated. For callers that pick
    /// a file by NAME (the current season's dungeon tables, say) instead of scanning a table folder.
    public static IReadOnlyList<string> FileNames => DataFiles;

    /// Reads every data file whose FILE NAME starts with filePrefix (e.g. "ego-gift-"), in index
    /// order. Only the leaf is matched, so both layouts answer the same way.
    ///
    /// The flat layout loses the FOLDER a TextAsset came from, and a table name can be a prefix of
    /// a longer one, so a folder scan folds the season's gift tables into the shorter "ego-gift"
    /// table: <c>ego-gift-mirrordungeon2..8.json</c> are unreachable that way and a gift table read
    /// through GetList stops at 46 of the season's 476 rows. A name prefix does not have that
    /// ambiguity (nothing else starts with "ego-gift-mirrordungeon-"), which is what makes it the
    /// right tool here - keep using GetList for tables whose FILES follow &lt;table&gt;-&lt;key&gt;.json.
    public static List<T> GetListByFileNamePrefix<T>(string filePrefix)
    {
        var result = new List<T>();

        foreach (var rel in DataFiles)
        {
            var leaf = Path.GetFileName(rel);
            if (!leaf.StartsWith(filePrefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (!leaf.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;

            var doc = ReadJson<ValList<T>>(Path.Combine(DataRoot, rel));
            if (doc?.list is not null) result.AddRange(doc.list);
        }
        return result;
    }

    /// Like GetList, but matches the ONE file whose name ends with resourcePath (e.g. a specific
    /// file within a folder that holds several JSON files). Empty if not found / bad json.
    public static List<T> GetListFromFile<T>(string resourcePath)
    {
        var suffix = resourcePath.Replace('\\', '/').TrimStart('/');
        var leaf = suffix[(suffix.LastIndexOf('/') + 1)..];

        foreach (var rel in DataFiles)
        {
            // Directory layout: .../mirrordungeon/mirrordungeon-07-extreme.json (full path).
            // Flat layout: static-data/mirrordungeon-07-extreme.json (file name only).
            if (!rel.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                && !Path.GetFileName(rel).Equals(leaf, StringComparison.OrdinalIgnoreCase))
                continue;
            return ReadJson<ValList<T>>(Path.Combine(DataRoot, rel))?.list ?? new List<T>();
        }
        return new List<T>();
    }

    /// Same folder scan as GetList, but each file IS one T (no { "list": [...] } wrapper).
    public static List<T> GetUnlisted<T>(string folder)
    {
        var result = new List<T>();

        foreach (var rel in FilesIn(folder))
        {
            if (!rel.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;

            var doc = ReadJson<T>(Path.Combine(DataRoot, rel));
            if (doc is not null) result.Add(doc);
        }
        return result;
    }

    /// A Localize file is one { "dataList": [ T, ... ] } document. Path is relative to the
    /// Localize root, e.g. "en/EN_Personalities.json".
    public static List<T> GetLocalizeList<T>(string resourcePath)
    {
        var want = resourcePath.Replace('\\', '/').TrimStart('/');

        foreach (var rel in LocalizeFiles)
        {
            if (!rel.Equals(want, StringComparison.OrdinalIgnoreCase)) continue;
            return ReadJson<DataList<T>>(Path.Combine(LocalizeRoot, rel))?.dataList ?? new List<T>();
        }
        return new List<T>();
    }

    /// Rust matches by path PREFIX, not by folder, so "en/EN_Skills" pulls in EN_Skills.json AND
    /// every EN_Skills_*.json beside it. Files that fail to parse are skipped, as in Rust.
    public static List<T> GetLocalizeListByPrefix<T>(string prefix)
    {
        var want = prefix.Replace('\\', '/').TrimStart('/');
        var result = new List<T>();

        foreach (var rel in LocalizeFiles)
        {
            if (!rel.StartsWith(want, StringComparison.OrdinalIgnoreCase)) continue;
            if (!rel.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;

            var doc = ReadJson<DataList<T>>(Path.Combine(LocalizeRoot, rel));
            if (doc?.dataList is not null) result.AddRange(doc.dataList);
        }
        return result;
    }

    private static string DataRoot
    {
        get { EnsureInitialized(); return _dataRoot ?? ""; }
    }

    private static string LocalizeRoot
    {
        get { EnsureInitialized(); return _localizeRoot ?? ""; }
    }

    // File lists are built once per Initialize: the extractor writes ~2000 small files and a
    // handler must not re-walk the tree per request.
    private static string[] DataFiles
    {
        get { EnsureInitialized(); return _dataFiles ??= Index(_dataRoot); }
    }

    private static string[] LocalizeFiles
    {
        get { EnsureInitialized(); return _localizeFiles ??= Index(_localizeRoot); }
    }

    /// The files a folder scan should read. Two layouts are supported, because the same root can
    /// come either from a hand-staged upstream checkout or from PortableLethe.UnityData:
    ///
    ///   &lt;root&gt;/StaticData/static-data/&lt;table&gt;/&lt;name&gt;.json   (upstream checkout)
    ///   &lt;root&gt;/StaticData/static-data/&lt;table&gt;-&lt;key&gt;.json    (extractor output, flat)
    ///
    /// The flat layout is resolved through StaticDataTables so a table whose name is a prefix of
    /// another one (ego / ego-gift) never swallows its neighbour's files.
    private static IEnumerable<string> FilesIn(string folder)
    {
        var norm = folder.Replace('\\', '/').TrimEnd('/');
        var prefix = norm + "/";

        var directory = new List<string>();
        foreach (var rel in DataFiles)
            if (rel.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) directory.Add(rel);
        if (directory.Count > 0) return directory;

        return FlatTable(norm[(norm.LastIndexOf('/') + 1)..]);
    }

    private static string[] FlatTable(string table)
    {
        lock (FlatGate)
        {
            _flatTables ??= BuildFlatTables();
            return _flatTables.TryGetValue(table, out var files) ? files : [];
        }
    }

    private static Dictionary<string, string[]> BuildFlatTables()
    {
        var stems = DataFiles
            .Select(rel => (Rel: rel, Stem: Path.GetFileName(rel)))
            .Where(x => x.Stem.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            .Select(x => (x.Rel, Stem: x.Stem[..^".json".Length]))
            .ToList();

        var tables = new HashSet<string>(StaticDataTables.All, StringComparer.OrdinalIgnoreCase);
        DiscoverUnknownTables(stems, tables);

        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rel, stem) in stems)
        {
            var table = LongestTable(stem, tables);
            if (table.Length == 0) continue;
            if (!map.TryGetValue(table, out var files)) map[table] = files = new List<string>();
            files.Add(rel);
        }
        return map.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
    }

    /// Promotes table names the shipped list does not know yet.
    ///
    /// The flat layout is a table name plus a key, and a key may itself contain hyphens
    /// (mirrordungeon-07-extreme). Without care, "personality-skill-01" (a table this build of the
    /// game added) would be filed under "personality" and its rows would pollute the identity
    /// list. So: when the remainder after the longest known table starts with an ALPHABETIC word
    /// that several files share, that word is a table of its own. A numeric or id-like first
    /// segment (mirrordungeon-07-…, personality-a1c9p2) is a key, not a table.
    private static void DiscoverUnknownTables(
        List<(string Rel, string Stem)> stems, HashSet<string> tables)
    {
        // A couple of passes, so a promoted table can promote the next level of its own names.
        for (var pass = 0; pass < 3; pass++)
        {
            var promoted = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var (_, stem) in stems)
            {
                var known = LongestTable(stem, tables);
                if (known.Length == 0 || stem.Length <= known.Length + 1) continue;

                var rest = stem[(known.Length + 1)..];
                var hyphen = rest.IndexOf('-');
                var word = hyphen < 0 ? rest : rest[..hyphen];
                if (word.Length < 3 || !word.All(char.IsLetter)) continue;

                var candidate = known + "-" + word;
                promoted[candidate] = promoted.TryGetValue(candidate, out var n) ? n + 1 : 1;
            }

            var added = false;
            foreach (var (candidate, count) in promoted)
            {
                if (count >= 2 && tables.Add(candidate)) added = true;
            }
            if (!added) return;
        }
    }

    /// The longest table name that prefixes a flat file's stem (exact match, or table + "-"), or
    /// "" when none does.
    ///
    /// A few shipped tables glue the key straight onto the name with NO separator
    /// (<c>stagenodereward1-0</c> … <c>stagenodereward91-30</c>, one file per story node; the same
    /// shape recurs under other old keys), so <c>&lt;table&gt;&lt;digit&gt;…-…</c> is that table too.
    /// Without this rule those files belong to no table at all: a folder scan silently returns the
    /// newer <c>&lt;table&gt;-&lt;key&gt;</c> files only (stagenodereward: 18 of 50 files, 218 of 616
    /// nodes), and everything built from that scan is short — the default chapter state in
    /// particular loses whole chapters, and the client then reports them as never cleared.
    private static string LongestTable(string stem, HashSet<string> tables)
    {
        var best = "";
        foreach (var table in tables)
        {
            if (table.Length <= best.Length) continue;
            if (stem.Equals(table, StringComparison.OrdinalIgnoreCase)
                || stem.StartsWith(table + "-", StringComparison.OrdinalIgnoreCase)
                || (stem.Length > table.Length
                    && stem.StartsWith(table, StringComparison.OrdinalIgnoreCase)
                    && char.IsAsciiDigit(stem[table.Length])
                    && stem.IndexOf('-', table.Length) > table.Length))
                best = table;
        }
        return best;
    }

    /// The web host calls Initialize with the resolved StaticDataDir. A library consumer that
    /// never does (unit tests, tooling) falls back to the same contract Program implements:
    /// STATIC_DATA_DIR when set, else &lt;app base&gt;/static, which simply reads as empty when
    /// nothing is there.
    private static void EnsureInitialized()
    {
        if (IsInitialized) return;
        lock (Gate)
        {
            if (IsInitialized) return;
            var fromEnvironment = Environment.GetEnvironmentVariable("STATIC_DATA_DIR");
            Initialize(string.IsNullOrWhiteSpace(fromEnvironment)
                ? Path.Combine(AppContext.BaseDirectory, "static")
                : fromEnvironment);
        }
    }

    private static string[] Index(string? root)
    {
        lock (Gate)
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return [];
            try
            {
                return Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories)
                    .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
            catch (IOException) { return []; }
            catch (UnauthorizedAccessException) { return []; }
        }
    }

    // A missing/unreadable/unparsable file is skipped, as Rust warns and skips: one bad table
    // must not take a request (or the start of the season) down.
    private static T? ReadJson<T>(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<T>(stream, Options);
        }
        catch (JsonException) { return default; }
        catch (IOException) { return default; }
        catch (UnauthorizedAccessException) { return default; }
    }

    private sealed class ValList<T>
    {
        public List<T>? list;
    }

    private sealed class DataList<T>
    {
        public List<T>? dataList;
    }
}

/// { "id": <n> } — the shape most static-data entries share.
public sealed class IdStruct
{
    public long id;
}

/// { "nodeid": <n> } — stagenodereward entries.
public sealed class NodeIdStruct
{
    public long nodeid;
}
