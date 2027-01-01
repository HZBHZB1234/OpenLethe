using System.Runtime.InteropServices;

namespace OpenLethe.Server.MirrorDungeon.Data;

// Port of lethe-server server/src/api/md/map/themepoolselector.rs ThemePool.
public sealed class MdThemePool
{
    public readonly Dictionary<long, ThemeStatic> pools;

    // The static themes plus the account's uploaded packs (Account.CustomTheme, via
    // MdCatalog.Current - Rust's ThemePool::load_from_db_or_default), so a custom pack's floor
    // finds its pack wherever a rule builds a pool.
    public MdThemePool()
    {
        pools = MdThemeData.AllThemes().ToDictionary(t => t.id, t => t);
    }

    // Further packs laid over those (an id given here wins). The rules' customThemes parameters
    // feed this; handlers no longer pass them, since MdCatalog already carries the account's.
    public MdThemePool(IEnumerable<ThemeStatic>? customThemes) : this()
    {
        foreach (var t in customThemes ?? Enumerable.Empty<ThemeStatic>())
            if (t is not null && t.id != 0) pools[t.id] = t;
    }

    public static List<long> GetCombinedEgoGiftPool(ThemeStatic t)
    {
        var combined = new List<long>(t.egoGiftPool);
        combined.AddRange(t.specificEgoGiftPool);
        return combined;
    }

    public static double[] GetEgoGiftWeights(long floor) => floor switch
    {
        0 => new[] { .75, .25 },
        1 => new[] { .625, .25, .125 },
        _ => new[] { .42, .26, .18, .13, .01 },
    };

    // Legacy floor-clear / additional reward pools retain their per-ID weights.
    public static List<long> EgoGiftWeighted(long floor, long egoId)
    {
        var tier = (MdEgoData.DetermineEgoTier(egoId) ?? 1) - 1;
        var weights = GetEgoGiftWeights(floor);
        var prob = tier >= 0 && tier < weights.Length ? weights[tier] : 0;
        return Enumerable.Repeat(egoId, (int)(100 * prob)).ToList();
    }

    public static long? SelectRandomEgoFromPool(List<long> pool, long floor, Func<long, bool> filter)
    {
        var weighted = pool.Where(filter).SelectMany(id => EgoGiftWeighted(floor, id)).ToList();
        return weighted.Count == 0 ? null : weighted[Random.Shared.Next(weighted.Count)];
    }

    public List<long> SelectRandomEgosFromPool(long themeId, int count, long floor)
    {
        if (!pools.TryGetValue(themeId, out var theme)) return new List<long>();
        var combined = GetCombinedEgoGiftPool(theme);

        var chosen = new List<long>();
        for (var i = 0; i < count; i++)
        {
            var picked = SelectRandomEgoFromPool(combined, floor, id => !chosen.Contains(id));
            if (picked is { } id2) chosen.Add(id2);
        }

        Random.Shared.Shuffle(CollectionsMarshal.AsSpan(chosen));
        return chosen;
    }

    // The gifts a pack's floor clear offers (a theme pool entry's egs): its fixedRewardEgoGifts
    // when it names any - all of them, whatever `count` is - else `count` random ones from its pool.
    public List<long> FloorRewardEgos(long themeId, int count, long floor) =>
        pools.TryGetValue(themeId, out var theme) && theme.fixedRewardEgoGifts is { Count: > 0 } fixedGifts
            ? new List<long>(fixedGifts)
            : SelectRandomEgosFromPool(themeId, count, floor);

    // The current season's drop pool (the newest dungeonId).
    private static DungeonEgoGiftDropPool? SeasonDropPool() =>
        MdThemeData.DropPools().OrderByDescending(p => p.dungeonId).FirstOrDefault();

    // The season's excludeEgoGifts when they apply to a run of this difficulty (see
    // DungeonEgoGiftDropPool.ExcludesFor), empty otherwise.
    private static HashSet<long> ExcludedGifts(DungeonEgoGiftDropPool? dropPool, long? dungeonIdx) =>
        dropPool is not null && dropPool.ExcludesFor(dungeonIdx)
            ? new HashSet<long>(dropPool.excludeEgoGifts)
            : new HashSet<long>();

    // What the pack itself hands out: its egoGiftPool plus its exclusive (specific) gifts, minus
    // the gifts the season's drop pool excludes - the hard-only ones (9156, 9160, ...) that
    // nearly every built-in pack lists but a normal run may not get. Empty for an unknown pack.
    // dungeonIdx: the run's difficulty (run.Idx); null keeps the normal-mode exclusion.
    public List<long> ThemeDropPool(long themeId, long? dungeonIdx = null)
    {
        if (!pools.TryGetValue(themeId, out var theme)) return new List<long>();
        var excluded = ExcludedGifts(SeasonDropPool(), dungeonIdx);
        return GetCombinedEgoGiftPool(theme).Where(id => !excluded.Contains(id)).Distinct().ToList();
    }

    // dungeonIdx: the run's difficulty (run.Idx). The season table only excludes its
    // excludeEgoGifts from normal runs (excludeTargetIdxList [0]), so a hard run's shop sells the
    // hard-only gifts too; null keeps the normal-mode pool.
    public List<long> ShopEgoGiftsPool(long themeId, long? dungeonIdx = null)
    {
        var dropPool = SeasonDropPool();
        if (dropPool is null) return new List<long>();

        var giftPool = new HashSet<long>(dropPool.egoGifts);
        var excluded = ExcludedGifts(dropPool, dungeonIdx);

        // Remove all pack exclusives before adding this pack (including its custom gifts).
        foreach (var t in pools.Values)
            giftPool.ExceptWith(t.specificEgoGiftPool);

        if (!pools.TryGetValue(themeId, out var theme)) return [];
        giftPool.UnionWith(GetCombinedEgoGiftPool(theme));
        giftPool.ExceptWith(excluded);

        // Rust removes every fixed-recipe OUTPUT from the shop pool (those are craft-only).
        giftPool.ExceptWith(MdEgoFusion.EgoRecipeMapping.Values);

        // Never on sale in any mode: the globally excluded gifts - Wealth (9800), A Certain
        // Philosophy (9799), the NO_SALE ones, ... Wealth and 9799 sit in the season pool and
        // outside excludeEgoGifts, so only this keeps them off the shelves.
        giftPool.ExceptWith(dropPool.globalExcludeEgoGifts);

        return giftPool.ToList();
    }

    // The gifts a start buff hands out with no pack attached ("gain a random Tier 1 E.G.O Gift"):
    // the season's drop pool less its excluded and globally excluded gifts, every pack's exclusives
    // and the fusion-only recipe outputs. Vestiges (9991-9995) are not in it.
    public List<long> GeneralGiftPool()
    {
        var dropPool = SeasonDropPool();
        if (dropPool is null) return new List<long>();

        var giftPool = new HashSet<long>(dropPool.egoGifts);
        giftPool.ExceptWith(dropPool.excludeEgoGifts);
        giftPool.ExceptWith(dropPool.globalExcludeEgoGifts);
        foreach (var t in pools.Values)
            giftPool.ExceptWith(t.specificEgoGiftPool);
        giftPool.ExceptWith(MdEgoFusion.EgoRecipeMapping.Values);
        return giftPool.OrderBy(id => id).ToList();
    }

    // Roll once when the pack is offered. The selected theme persists these
    // IDs; entering the shop or reloading must never regenerate its rate-ups.
    public List<long> RateUpGifts(long themeId, long dungeonIdx, Random? random = null)
    {
        if (!pools.TryGetValue(themeId, out var theme)) return [];
        var rng = random ?? Random.Shared;
        var chances = theme.specificEgoGiftForUpegsProbs ?? MdCommonTable.SpecificGiftUpChances;
        var special = theme.specificEgoGiftPool.ToHashSet();
        var regulars = new List<long>();
        var exclusives = new List<long>();
        foreach (var id in ThemeDropPool(themeId, dungeonIdx))
        {
            if (MdEgoData.DetermineEgoTier(id) is not (>= 1 and <= 5)) continue;
            if (!special.Contains(id)) regulars.Add(id);
            else if (!theme.excludeSpecificEgoGiftFromUpEgs) exclusives.Add(id);
        }

        var picks = new List<long>(4);
        for (var i = 0; i < 4; i++)
        {
            var preferSpecific = i < chances.Count && rng.NextDouble() < chances[i];
            var from = (preferSpecific || regulars.Count == 0) && exclusives.Count > 0
                ? exclusives : regulars;
            if (from.Count == 0) break;
            var index = rng.Next(from.Count);
            picks.Add(from[index]);
            from.RemoveAt(index);
        }
        return picks;
    }

    public List<long> SelectRandomShopEgos(long themeId, int count, long floor, string? keyword,
        IReadOnlyCollection<long>? owned = null, bool boosted = false, long? dungeonIdx = null,
        IReadOnlyCollection<long>? rateUps = null, Random? random = null)
    {
        var gifts = ShopEgoGiftsPool(themeId, dungeonIdx);
        if (owned is { Count: > 0 }) gifts.RemoveAll(owned.Contains);
        var weights = MdGiftRolls.ShopWeights(floor, boosted, MdGiftRolls.HasKeyword(keyword));
        return MdGiftRolls.Draw(gifts, count, floor, weights, keyword, rateUps, random ?? Random.Shared);
    }

    // Battle popups may offer an owned gift. Claiming it handles conversion to a Vestige.
    internal long? BattleGift(long themeId, long dungeonIdx, long floor, IReadOnlyCollection<long>? rateUps, Random rng)
    {
        var gifts = ThemeDropPool(themeId, dungeonIdx);
        var picked = MdGiftRolls.Draw(gifts, 1, floor, MdGiftRolls.BattleWeights(floor), null, rateUps, rng);
        return picked.Count == 0 ? null : picked[0];
    }
}
