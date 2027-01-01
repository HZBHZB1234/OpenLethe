namespace OpenLethe.Server.MirrorDungeon.Data;

// MD8 empirical weights, in basis points for tiers I..IV. F is the server map's
// zero-based floor, not the number of level adders. The grade is drawn before
// the ID so adding more gifts to a tier doesn't make that tier more likely.
internal static class MdGiftRolls
{
    private static readonly int[][] Shop =
    [
        [7567, 2035,  398,   0],
        [6543, 2728,  729,   0],
        [5345, 3483, 1014, 158],
        [4173, 4292, 1305, 230],
        [3052, 5055, 1577, 316],
        [2697, 5049, 1874, 380],
    ];

    private static readonly int[][] KeywordShop =
    [
        [7686, 1853,  461,   0],
        [6364, 2893,  743,   0],
        [5145, 3527, 1142, 186],
        [3824, 4460, 1467, 249],
        [3015, 4867, 1755, 363],
        [2697, 4934, 1965, 404],
    ];

    private static readonly int[][] Battle =
    [
        [7463, 2050,  487,   0], // floor 2
        [6557, 2685,  691,  67], // floor 3
        [5265, 3496, 1064, 175], // floor 4 onward
    ];

    // 22 observations per 235,293 floor 3+ shop slots. Only one random battle
    // observation, so use the same estimate there, subject to pack eligibility.
    private const int LunarMemoryPpm = 94;
    private const long LunarMemory = 9083;

    internal static ReadOnlySpan<int> ShopWeights(long floor, bool boosted, bool keyword) =>
        (keyword ? KeywordShop : Shop)[(int)Math.Clamp(floor, 0, 4) + (boosted ? 1 : 0)];

    internal static ReadOnlySpan<int> BattleWeights(long floor) =>
        Battle[(int)Math.Clamp(floor, 1, 3) - 1];

    internal static bool HasKeyword(string? keyword) => !string.IsNullOrEmpty(keyword) && keyword != "None";

    private readonly record struct Entry(long Id, double Weight);

    internal static List<long> Draw(IEnumerable<long> pool, int count, long floor, ReadOnlySpan<int> weights,
        string? keyword, IReadOnlyCollection<long>? rateUps, Random rng)
    {
        if (count <= 0) return [];
        var keywordBoost = HasKeyword(keyword) ? MdCommonTable.KeywordRefreshWeightMultiplier : 1.0;
        // Legacy saves used this constant placeholder for every pack, including
        // packs that do not contain these IDs. Never give it a permanent bonus.
        var upBoost = rateUps is { Count: > 0 } && !rateUps.SequenceEqual([9051L, 9048L, 9001L, 9066L])
            ? MdCommonTable.AppearanceRateUpMultiplier : 1.0;
        var buckets = new List<Entry>[] { new(), new(), new(), new() };
        var lunar = false;
        foreach (var id in pool.Distinct())
        {
            var tier = MdEgoData.DetermineEgoTier(id);
            if (tier == 5 && id == LunarMemory && floor >= 2) lunar = true;
            if (tier is not (>= 1 and <= 4) || (tier == 4 && floor < 2)) continue;
            var index = (int)tier.Value - 1;
            if (weights[index] == 0) continue;

            var weight = rateUps?.Contains(id) == true ? upBoost : 1.0;
            if (keywordBoost != 1.0 && MdEgoData.GetById(id)?.keyword == keyword)
                weight *= keywordBoost;
            if (double.IsFinite(weight) && weight > 0)
                buckets[index].Add(new Entry(id, weight));
        }

        var result = new List<long>();
        while (result.Count < count)
        {
            if (lunar && rng.Next(1_000_000) < LunarMemoryPpm)
            {
                lunar = false;
                result.Add(LunarMemory);
                continue;
            }

            // Remove exhausted/locked grades from the denominator on every draw.
            var total = 0;
            for (int i = 0; i < buckets.Length; i++)
                if (buckets[i].Count > 0) total += weights[i];
            if (total == 0) break;
            var roll = rng.Next(total);
            for (int i = 0; i < buckets.Length; i++)
            {
                var choices = buckets[i];
                if (choices.Count == 0) continue;
                if (roll >= weights[i])
                {
                    roll -= weights[i];
                    continue;
                }
                var target = rng.NextDouble() * choices.Sum(x => x.Weight);
                var j = 0;
                while (j < choices.Count - 1 && target >= choices[j].Weight)
                {
                    target -= choices[j].Weight;
                    j++;
                }
                result.Add(choices[j].Id);
                choices.RemoveAt(j);
                break;
            }
        }
        return result;
    }
}
