using System.Text.Json.Nodes;
using OpenLethe.Resources;
using OpenLethe.Server.MirrorDungeon.Data;
using OpenLethe.Server.MirrorDungeon.Rules;

namespace OpenLethe.Server;

// Port of lethe-server/models/src/data/mod.rs get_md_ego_by_id +
// models/src/mirror_dungeon/ego.rs Ego (only the fields MD-shop handlers need).
public sealed class MdEgo
{
    public long id;
    public long price;
    public List<JsonNode>? upgradeDataList;
    public List<string> tag = new();
    public string? keyword;
    // Cursed gifts (Hollow Pride 9294, 9227/9229/9231): after useLimit counted uses - the client
    // reports the count as un in an exit's updatedEgoGifts - the gift turns into convertDataList[0].
    public long useLimit;
    public List<long>? convertDataList;
}

// static-data/mirror-dungeon-common-data/*.json (unlisted, one object per file) - same
// folder MdEgoFusion's combine tables come from. Rust models/src/mirror_dungeon/ego.rs
// EgoGiftUpgradeCostTable. Also carries starlightInfo (read separately below for the
// start-of-run buff-point bonus).
public sealed class EgoGiftUpgradeCostTableFile
{
    public UpgradeCostTableData? egoGiftUpgradeCostTable;
    public MdCommonStarlightInfo? starlightInfo;
}

public sealed class MdCommonStarlightInfo
{
    public long detectThemeFloorDefaultPoint;
    // Cost of re-rolling the floor-1 start-buff E.G.O gift popups (RefreshMirrorDungeonStartBuff
    // EgoGiftByStarlight): 10 in the current season's starlightInfo.
    public long startBuffEgoGiftRefreshDefaultPoint;
}

public sealed class UpgradeCostTableData
{
    public List<UpgradeCostTierRow> table = new();
}

public sealed class UpgradeCostTierRow
{
    public long tier;
    public List<long> cost = new();
}

public static class MdEgoData
{
    // The mirror-dungeon E.G.O gift tables, as a FILE-NAME prefix list. The flat layout a local
    // extraction writes keeps only the TextAsset name ("ego-gift-mirrordungeon8.json"), and
    // StaticData's flat grouping folds those into the shorter "ego-gift" table, so a folder scan
    // returns 54 of the 476 gifts this season can hand out - the shop sells ~11% of its pool and a
    // keyword refresh matches nothing. A name prefix is unambiguous, so the family is read that way
    // instead: the same files the upstream checkout keeps in one static-data/ego-gift-mirrordungeon/
    // folder. The season's own tables come first (first-wins), and the stale per-chapter event
    // tables (ego-gift-a1c*, ego-gift-buff) are deliberately absent - they redefine a few gift ids
    // without a price or keyword, so letting them answer GetById would break those gifts' pricing.
    private static readonly string[] GiftFilePrefixes =
    [
        "ego-gift-mirrordungeon",       // the md1..md8 season tables (+ their -extreme / -hb variants)
        "ego-gift-story-",              // story-pack gifts the MD pools hand out
        "ego-gift-walpu",               // Walpurgisnacht (event) gifts
        "ego-gift-hellschickendungeon", // story-dungeon gifts (same folder upstream)
    ];

    // ponytail: memoize the scan - handlers call this per-request; data is static.
    private static readonly Lazy<List<MdEgo>> Data = new(() =>
    {
        var seen = new HashSet<long>();
        var rows = new List<MdEgo>();
        foreach (var prefix in GiftFilePrefixes)
            foreach (var row in StaticData.GetListByFileNamePrefix<MdEgo>(prefix))
                if (row is not null && row.id != 0 && seen.Add(row.id)) rows.Add(row);
        return rows;
    });

    // mirror-dungeon-common-data's egoGiftUpgradeCostTable, with the request's upload laid over it
    // (MdCommonSource.Current).
    private static UpgradeCostTableData? UpgradeCostTable =>
        MdCommonSource.Current.View<EgoGiftUpgradeCostTableFile>().egoGiftUpgradeCostTable;

    // SelectFormation's start-buff-point bonus (60 base + this = capture's 80). Sourced from
    // the same mirror-dungeon-common-data file's starlightInfo.detectThemeFloorDefaultPoint -
    // it's the same "default point grant" constant the starlight system reuses (byte-confirmed
    // equal to the observed +20 bonus; only one capture record exercises this).
    public static long DetectThemeFloorDefaultPoint =>
        MdCommonSource.Current.View<EgoGiftUpgradeCostTableFile>().starlightInfo?.detectThemeFloorDefaultPoint ?? 0;

    // RefreshMirrorDungeonStartBuffEgoGiftByStarlight's cost (10 in md8). Sourced from the same
    // common-data starlightInfo as DetectThemeFloorDefaultPoint, so an upload can override it.
    public static long StartBuffEgoGiftRefreshDefaultPoint =>
        MdCommonSource.Current.View<EgoGiftUpgradeCostTableFile>().starlightInfo?.startBuffEgoGiftRefreshDefaultPoint ?? 0;

    // First-wins on duplicate id, preserving the old FirstOrDefault scan's answer.
    private static readonly Lazy<Dictionary<long, MdEgo>> ById = new(() =>
    {
        var d = new Dictionary<long, MdEgo>();
        foreach (var e in Data.Value) d.TryAdd(e.id, e);
        return d;
    });

    // The account's uploaded gifts (MdCatalog.Current) answer first, the static table after.
    public static MdEgo? GetById(long id) => MdCatalog.Current?.Gift(id) ?? ById.Value.GetValueOrDefault(id);

    public static List<long> AllIds() => All().Select(e => e.id).ToList();

    // The E.G.O gift compendium's set (GetMirrorDungeonEgoGiftRecord): every gift THIS SEASON can
    // hand out, plus whatever the account uploaded. The season's drop pool is the authority - its
    // egoGifts, plus its excludeEgoGifts (excludeTargetIdxList is [0], i.e. they only skip NORMAL
    // runs, so a hard run still drops them) and its globalExcludeEgoGifts (a subset of egoGifts) -
    // inside the gift tables, plus the five Vestige materials, which are fusion pieces and never
    // drop. 470 + 1 + 5 = the 476 the client's compendium shows. Reading the whole gift table
    // instead would report 515 (every story/event gift ever shipped, 9242 included).
    public static List<long> RecordIds()
    {
        var catalog = MdCatalog.Current;
        var season = SeasonGiftIds();
        var seen = new HashSet<long>();
        var ids = new List<long>();

        foreach (var gift in All())
        {
            // An uploaded gift is explored because the account has it, season pool or not.
            if (!season.Contains(gift.id) && catalog?.Gift(gift.id) is null) continue;
            if (seen.Add(gift.id)) ids.Add(gift.id);
        }
        return ids;
    }

    // The current season's gift ids (see RecordIds). No season drop pool (a stale extraction, a
    // story-MD-only run) -> every row the tables have, so the compendium still answers with what
    // GetById can resolve rather than nothing.
    private static HashSet<long> SeasonGiftIds()
    {
        var pool = MdThemeData.DropPools().FirstOrDefault(p => p.dungeonId == StartRunRules.CurrentDungeonId);
        if (pool is null) return All().Select(gift => gift.id).ToHashSet();

        var ids = new HashSet<long>();
        ids.UnionWith(pool.egoGifts);
        ids.UnionWith(pool.excludeEgoGifts);
        ids.UnionWith(pool.globalExcludeEgoGifts);
        // Dark/Faint/Twinkling/Brilliant/Lunar (9991-9995): the tier-matched Vestiges GrantEgoGift
        // hands out when a gift is already owned. The pools never list them.
        for (var tier = 1; tier <= 5; tier++) ids.Add(StartBuffEffects.VestigeOfTier(tier));
        return ids;
    }

    // The static table alone - for MdCatalog's overlay and anything cached process-wide.
    internal static List<MdEgo> StaticGifts() => Data.Value;

    // Every gift this request can see: the static table with the account's uploads laid over it.
    private static List<MdEgo> All() => MdCatalog.Current?.AllGifts ?? Data.Value;

    public static long UpgradeCost(long price, long desiredUl) => ((price * desiredUl / 3) / 10) * 10;

    // Port of the classic MD upgrade_ego_gift_mirror_dungeon.rs cost lookup: a flat
    // per-tier table (mirror-dungeon-common-data-<season>.json egoGiftUpgradeCostTable),
    // NOT the price-based UpgradeCost formula above (that one's still what Story-MD
    // uses - untouched here). cost[desiredUl-1] for the gift's DetermineEgoTier.
    // Byte-verified against 11/12 captured records - see task-12-report.md for the
    // one holdout (gift 9055, seq289: table predicts 100, capture shows 70).
    public static long TierUpgradeCost(long egoGiftId, long desiredUl)
    {
        var tier = DetermineEgoTier(egoGiftId);
        var row = UpgradeCostTable?.table.FirstOrDefault(t => t.tier == tier);
        if (row is null || desiredUl < 1 || desiredUl > row.cost.Count) return 0;
        return row.cost[(int)desiredUl - 1];
    }

    // Port of models/src/mirror_dungeon/ego_gift_fusion.rs determine_ego_tier.
    public static long? DetermineEgoTier(long id)
    {
        var tag = GetById(id)?.tag.FirstOrDefault(t => t.StartsWith("TIER_", StringComparison.Ordinal));
        if (tag is null) return null;
        var suffix = tag[(tag.LastIndexOf('_') + 1)..];
        return long.TryParse(suffix, out var tier) ? tier : null;
    }

    /// Port of models/src/data/egogifts.rs get_random_md_ego_gifts. Weighted sample WITH
    /// replacement (Rust samples the distribution `count` times independently, so duplicates
    /// are possible - do not dedupe). Keys off tag.First(), NOT DetermineEgoTier, matching Rust.
    public static List<long> GetRandomMdEgoGifts(int count)
    {
        var eligible = All().Where(e => e.tag.FirstOrDefault() != "TIER_5").ToList();
        if (eligible.Count == 0) return new List<long>();

        var weights = eligible.Select(e => e.tag.FirstOrDefault() == "TIER_4" ? 1 : 10).ToList();
        var total = weights.Sum();

        var picked = new List<long>(count);
        for (var i = 0; i < count; i++)
        {
            var roll = Random.Shared.Next(total);
            var acc = 0;
            for (var j = 0; j < eligible.Count; j++)
            {
                acc += weights[j];
                if (roll < acc) { picked.Add(eligible[j].id); break; }
            }
        }
        return picked;
    }
}
