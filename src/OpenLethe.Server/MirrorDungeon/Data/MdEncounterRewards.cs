namespace OpenLethe.Server.MirrorDungeon.Data;

// The table decides which popups occur. Gift grade weights only apply once
// GetEgogift has fired. Each entry gets its own independent roll.
internal static class MdEncounterRewards
{
    private sealed class Table
    {
        public List<Encounter> encounters = [];
    }

    private sealed class Encounter
    {
        public string encounterType = "";
        public List<FloorRow> floorList = [];
    }

    private sealed class FloorRow
    {
        public int floor = 0;
        public List<Reward> rewardList = [];
    }

    internal sealed class Reward
    {
        public string type = "";
        public double probability = 0;
        public int showNumber = 1;
        public int selectNumber = 1;
    }

    private static readonly Lazy<List<Encounter>>[] Tables =
        new[] { "normal", "hard", "infinite", "extreme" }
            .Select(mode => new Lazy<List<Encounter>>(() => SeasonTables.Load<Table>(
                "mirrordungeon-encounterinfo", "mirrordungeon-encounterinfos-{0:00}-" + mode + ".json")
                .FirstOrDefault()?.encounters ?? []))
            .ToArray();

    internal static IReadOnlyList<Reward> For(long difficulty, long floor, long encounter)
    {
        var kind = encounter switch { 1 => "BATTLE", 2 => "HARD_BATTLE", 5 => "AB_BATTLE", _ => null };
        if (kind is null) return [];
        var rows = Tables[Math.Clamp(difficulty, 0, Tables.Length - 1)].Value
            .FirstOrDefault(e => e.encounterType == kind)?.floorList;
        // Custom packs may put a battle outside its normal floor range.
        var row = rows?.MinBy(r => Math.Abs((long)r.floor - 1 - floor));
        if (row is not null) return row.rewardList;

        // An incomplete extraction should not disable all battle rewards.
        List<Reward> fallback = [];
        if (encounter != 1)
            fallback.Add(new Reward { type = "GetEgogift", probability = encounter == 2 ? 1 : .75 });
        fallback.Add(new Reward
        {
            type = "GetBattleRewardCase", showNumber = floor <= 1 ? 2 : 3,
            probability = encounter switch
            {
                2 => floor < 3 ? .33 : .5,
                5 => floor < 3 ? .2 : .25,
                _ => floor == 0 ? .075 : floor < 3 ? .1 : .125,
            },
        });
        return fallback;
    }
}
