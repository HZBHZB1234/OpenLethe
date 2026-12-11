using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace OpenLethe.Server.Extraction;

/// The name and title one mod locale file gives a custom identity, raw: mod authors write Unity rich
/// text ("<color=#9ea77d><link="Kal'tsit">凯尔希</color></link>") and the dashboard strips it.
public sealed record ModText(string? Name, string? Title);

/// One custom identity as the mods on this machine describe it.
public sealed record ModPersonality(
    long Id,
    long CharacterId,
    string Mod,
    IReadOnlyList<KeyValuePair<string, ModText>> Locales,
    string? ProfilePng,
    string? CgPng);

/// <summary>
/// The custom identities a player's mods add - and where their text and pictures live.
///
/// The save editor only knows a custom identity as {id, characterId} (uploaded by the client mod at
/// /custom/upload/personality), so a card used to show its bare id and never had artwork: the id is
/// invented by the mod author, so it is in no localisation table and in no addressables bundle.
///
/// Everything the card needs is nevertheless on the player's disk, in the mod folder itself:
///
///   &lt;mods&gt;/&lt;Mod&gt;/custom_limbus_data/personality/*.json     {"list":[{id, characterId, ...}]}
///   &lt;mods&gt;/&lt;Mod&gt;/custom_limbus_locale/&lt;Lang&gt;/personalityList/*.json
///                                                    {"104970":{"name":"二阶堂希罗","title":"…"}}
///   &lt;mods&gt;/&lt;Mod&gt;/custom_sprites/profile_&lt;id&gt;.png   the identity card (square)
///   &lt;mods&gt;/&lt;Mod&gt;/custom_sprites/cg_&lt;id&gt;.png         the E.G.O / awakening picture
///
/// &lt;mods&gt; is MOD_FILES_DIR/Lethe/mods in a real install (the framework points MOD_FILES_DIR at the
/// game's BepInEx/plugins), with the game directory as the fallback for a bare `dotnet run`.
///
/// The index is rebuilt when the mod tree changes. A file edited in place is only noticed on the next
/// start - the stamp watches directory write times, because the artwork cache it feeds is itself
/// verified once per process (see ArtCache), so waiting for a restart costs nothing.
/// </summary>
public static class ModContent
{
    private const string PersonalityFolder = "custom_limbus_data/personality";
    private const string LocaleFolder = "custom_limbus_locale";
    private const string PersonalityLocaleFolder = "personalityList";
    private const string SpriteFolder = "custom_sprites";

    /// A mod picture bigger than this is not card art; refuse it rather than serve it.
    private const long MaxPngBytes = 32L * 1024 * 1024;

    private static readonly Dictionary<long, ModPersonality> None = new();

    /// How long a rebuilt index is trusted before the directory stamp is read again. The artwork
    /// route asks once per picture (200 of them per page), and a stat per mod directory per picture
    /// is pure overhead: the stamp only changes when the player installs or removes a mod.
    private const int RecheckMs = 500;

    private static readonly ConcurrentDictionary<string, Cache> Caches = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Cache
    {
        public readonly object Gate = new();
        public string Stamp = "";
        public long CheckedAt;
        public Dictionary<long, ModPersonality> Ids = None;
    }

    // --- discovery -------------------------------------------------------------

    /// The mods directory this machine actually has, or null when no mods are installed at all.
    public static string? Root(LocalPaths paths)
    {
        foreach (var candidate in Roots(paths))
        {
            if (Directory.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static IEnumerable<string> Roots(LocalPaths paths)
    {
        if (!string.IsNullOrWhiteSpace(paths.ModFilesDir))
            yield return Path.Combine(paths.ModFilesDir, "Lethe", "mods");

        if (!string.IsNullOrWhiteSpace(paths.GameDir))
            yield return Path.Combine(paths.GameDir, "BepInEx", "plugins", "Lethe", "mods");
    }

    /// Every custom identity the mods declare, by id. Empty (never null) when there are no mods.
    public static IReadOnlyDictionary<long, ModPersonality> All(LocalPaths paths)
    {
        var root = Root(paths);
        if (root is null) return None;

        var cache = Caches.GetOrAdd(root, _ => new Cache());
        lock (cache.Gate)
        {
            var now = Environment.TickCount64;
            if (now - cache.CheckedAt < RecheckMs) return cache.Ids;

            cache.CheckedAt = now;
            var stamp = StampFor(root);
            if (stamp != cache.Stamp)
            {
                cache.Ids = Build(root);
                cache.Stamp = stamp;
            }

            return cache.Ids;
        }
    }

    public static ModPersonality? Find(LocalPaths paths, long id) =>
        id > 0 && All(paths).TryGetValue(id, out var entry) ? entry : null;

    /// The PNG a mod ships for one picture, or null. `kind` follows the artwork route's spelling.
    public static string? Sprite(LocalPaths paths, string kind, long id)
    {
        var entry = Find(paths, id);
        if (entry is null) return null;

        return kind.StartsWith("ego", StringComparison.OrdinalIgnoreCase)
            ? entry.CgPng
            : entry.ProfilePng ?? entry.CgPng;
    }

    /// A stamp of the mod tree for the artwork cache: installing, removing or overwriting a mod has
    /// to invalidate pictures that were decoded from it.
    public static string Stamp(LocalPaths paths)
    {
        var root = Root(paths);
        return root is null ? "" : StampFor(root);
    }

    /// Test hook: drop the cached indexes so a fixture tree is read again.
    internal static void ResetForTests() => Caches.Clear();

    // --- index -----------------------------------------------------------------

    private static Dictionary<long, ModPersonality> Build(string root)
    {
        var accumulating = new Dictionary<long, Accumulator>();

        foreach (var modDir in Directory.EnumerateDirectories(root).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            var mod = Path.GetFileName(modDir);
            var pictures = Sprites(modDir);

            // Declared identities carry the characterId the upload omits when it is 0.
            foreach (var definition in Definitions(modDir))
            {
                var accumulator = Get(accumulating, definition.Id, mod);
                if (accumulator.CharacterId == 0) accumulator.CharacterId = definition.CharacterId;
            }

            foreach (var (lang, texts) in Locales(modDir))
            {
                foreach (var (id, text) in texts)
                {
                    var accumulator = Get(accumulating, id, mod);
                    if (!accumulator.Locales.Any(pair => pair.Key.Equals(lang, StringComparison.OrdinalIgnoreCase)))
                        accumulator.Locales.Add(new KeyValuePair<string, ModText>(lang, text));
                }
            }

            foreach (var (id, profile, cg) in pictures)
            {
                var accumulator = Get(accumulating, id, mod);
                accumulator.ProfilePng ??= profile;
                accumulator.CgPng ??= cg;
            }
        }

        var result = new Dictionary<long, ModPersonality>(accumulating.Count);
        foreach (var (id, accumulator) in accumulating)
        {
            result[id] = new ModPersonality(id, accumulator.CharacterId, accumulator.Mod,
                accumulator.Locales, accumulator.ProfilePng, accumulator.CgPng);
        }
        return result;
    }

    /// First mod in ordinal order wins for an id two mods both declare - deterministic, and logged by
    /// nothing because the collision is the mod author's business, not the player's.
    private static Accumulator Get(Dictionary<long, Accumulator> map, long id, string mod)
    {
        if (map.TryGetValue(id, out var existing)) return existing;
        var created = new Accumulator { Mod = mod };
        map[id] = created;
        return created;
    }

    private sealed class Accumulator
    {
        public string Mod = "";
        public long CharacterId;
        public List<KeyValuePair<string, ModText>> Locales = new();
        public string? ProfilePng;
        public string? CgPng;
    }

    private static IEnumerable<(long Id, long CharacterId)> Definitions(string modDir)
    {
        foreach (var file in Jsons(modDir, PersonalityFolder))
        {
            using var doc = TryParse(file);
            if (doc is null) continue;
            if (!doc.RootElement.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var item in list.EnumerateArray())
            {
                if (!TryLong(item, "id", out var id)) continue;
                TryLong(item, "characterId", out var characterId);
                yield return (id, characterId);
            }
        }
    }

    private static IEnumerable<(string Lang, IReadOnlyList<KeyValuePair<long, ModText>> Texts)> Locales(string modDir)
    {
        var localeRoot = Path.Combine(modDir, LocaleFolder);
        if (!Directory.Exists(localeRoot)) yield break;

        foreach (var langDir in Directory.EnumerateDirectories(localeRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            var texts = new List<KeyValuePair<long, ModText>>();
            foreach (var file in Jsons(langDir, PersonalityLocaleFolder))
            {
                using var doc = TryParse(file);
                if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object) continue;

                // {"104970": {"name": …, "title": …}, …} - a mod may keep several ids in one file.
                foreach (var property in doc.RootElement.EnumerateObject())
                {
                    if (!long.TryParse(property.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
                        continue;
                    if (property.Value.ValueKind != JsonValueKind.Object) continue;

                    texts.Add(new KeyValuePair<long, ModText>(id, new ModText(
                        Text(property.Value, "name"), Text(property.Value, "title"))));
                }
            }

            if (texts.Count > 0)
                yield return (Path.GetFileName(langDir), texts);
        }
    }

    private static IEnumerable<(long Id, string? Profile, string? Cg)> Sprites(string modDir)
    {
        var folder = Path.Combine(modDir, SpriteFolder);
        if (!Directory.Exists(folder)) yield break;

        var profiles = new Dictionary<long, string>();
        var cgs = new Dictionary<long, string>();

        foreach (var png in Directory.EnumerateFiles(folder, "*.png").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var leaf = Path.GetFileNameWithoutExtension(png);
            if (IdAfter(leaf, "profile_") is { } profile) profiles.TryAdd(profile, png);
            else if (IdAfter(leaf, "cg_") is { } cg) cgs.TryAdd(cg, png);
        }

        foreach (var id in profiles.Keys.Union(cgs.Keys).OrderBy(id => id))
            yield return (id, profiles.GetValueOrDefault(id), cgs.GetValueOrDefault(id));
    }

    /// "profile_104970" -> 104970.
    private static long? IdAfter(string leaf, string prefix) =>
        leaf.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
        && long.TryParse(leaf[prefix.Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
        && id > 0
            ? id
            : null;

    // --- stamp -----------------------------------------------------------------

    private static string StampFor(string root)
    {
        var parts = new List<string>(1 + 8);
        Add(parts, root);

        try
        {
            foreach (var modDir in Directory.EnumerateDirectories(root).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                Add(parts, modDir);
                Add(parts, Path.Combine(modDir, SpriteFolder));
                Add(parts, Path.Combine(modDir, LocaleFolder));
                Add(parts, Path.Combine(modDir, PersonalityFolder));
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return string.Join('\n', parts);
    }

    private static void Add(List<string> parts, string directory)
    {
        try
        {
            var info = new DirectoryInfo(directory);
            parts.Add($"{directory}|{(info.Exists ? info.LastWriteTimeUtc.Ticks : 0)}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
    }

    // --- files -----------------------------------------------------------------

    /// Every *.json under &lt;modDir&gt;/&lt;relative&gt;, recursively - mod authors nest freely.
    private static IEnumerable<string> Jsons(string modDir, string relative)
    {
        var directory = Path.Combine(modDir, relative.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(directory)) return [];

        try
        {
            return Directory.EnumerateFiles(directory, "*.json", SearchOption.AllDirectories)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    private static JsonDocument? TryParse(string file)
    {
        try
        {
            // The file is read whole: a locale file is a few kilobytes, and a JsonDocument is the only
            // shape that survives a mod's arbitrary nesting without a model per variant.
            return JsonDocument.Parse(File.ReadAllBytes(file));
        }
        catch (JsonException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static bool TryLong(JsonElement element, string name, out long value)
    {
        value = 0;
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var property))
            return false;

        return property.ValueKind switch
        {
            JsonValueKind.Number => property.TryGetInt64(out value),
            JsonValueKind.String => long.TryParse(property.GetString(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out value),
            _ => false,
        };
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    /// True when a picture file exists and is small enough to serve. The bytes are not decoded: a mod
    /// ships a finished PNG, and re-encoding it would only lose quality.
    public static bool IsServablePng(string? path, out long size)
    {
        size = 0;
        if (string.IsNullOrEmpty(path)) return false;

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length is <= 8 or > MaxPngBytes) return false;

            Span<byte> signature = stackalloc byte[8];
            using var stream = File.OpenRead(path);
            if (stream.Read(signature) < 8) return false;

            // 89 50 4E 47 0D 0A 1A 0A
            if (signature[0] != 0x89 || signature[1] != 0x50 || signature[2] != 0x4E || signature[3] != 0x47)
                return false;

            size = info.Length;
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
