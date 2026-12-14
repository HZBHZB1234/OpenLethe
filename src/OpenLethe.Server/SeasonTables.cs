using System.Globalization;
using OpenLethe.Resources;
using OpenLethe.Server.MirrorDungeon.Rules;

namespace OpenLethe.Server;

/// Picks the CURRENT SEASON's mirrordungeon tables.
///
/// <para>These tables are one file per season (<c>mirrordungeon-08-extreme.json</c>,
/// <c>mirrordungeon-constraint-08.json</c>), and the client stops shipping an old season's files
/// once a new one arrives: 1.121.0 (MD8) has <c>-08</c> only, no <c>-07</c> at all. A rule that
/// pins a season number therefore reads an absent file and gets an empty list - the MD shop loses
/// its slot counts and its heal table (empty shop, free heals, free formation swaps), floor
/// constraints disappear, and exit rewards fall back to nothing.</para>
///
/// <para>So: the season <see cref="StartRunRules.CurrentDungeonId"/> names, then the newest season
/// the extracted data actually has, newest first. The fallback covers a stale extraction that
/// still holds last season's tables (and the hand-staged upstream checkout, whose data is not the
/// player's).</para>
internal static class SeasonTables
{
    /// Loads <c>static-data/&lt;folder&gt;/&lt;fileTemplate for the season&gt;</c>, the first season
    /// that has a non-empty file winning. Empty when no season has one.
    public static List<T> Load<T>(string folder, string fileTemplate)
    {
        foreach (var season in Seasons())
        {
            var leaf = string.Format(CultureInfo.InvariantCulture, fileTemplate, season);
            var rows = StaticData.GetListFromFile<T>("static-data/" + folder + "/" + leaf);
            if (rows.Count > 0) return rows;
        }
        return new List<T>();
    }

    private static IEnumerable<long> Seasons()
    {
        var current = StartRunRules.CurrentDungeonId;
        yield return current;
        foreach (var season in SeasonsInData())
            if (season != current) yield return season;
    }

    // The seasons the extracted data has a mirror-dungeon table for, newest first.
    private static IEnumerable<long> SeasonsInData() =>
        StaticData.FileNames
            .Select(rel => SeasonOf(Path.GetFileName(rel)))
            .Where(season => season > 0)
            .Distinct()
            .OrderByDescending(season => season);

    // "mirrordungeon-08-extreme.json" / "mirrordungeon-constraint-08.json" -> 8, else 0. Two digits,
    // because that is how the game names them; "mirrordungeon-abbattle6-extreme.json" has no season.
    private static long SeasonOf(string fileName)
    {
        const string Prefix = "mirrordungeon-";
        if (!fileName.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return 0;

        var rest = fileName[Prefix.Length..];
        if (rest.StartsWith("constraint-", StringComparison.OrdinalIgnoreCase)) rest = rest["constraint-".Length..];
        if (rest.Length < 3 || !char.IsAsciiDigit(rest[0]) || !char.IsAsciiDigit(rest[1])) return 0;
        if (rest[2] != '-' && rest[2] != '.') return 0;
        return long.Parse(rest[..2], CultureInfo.InvariantCulture);
    }
}
