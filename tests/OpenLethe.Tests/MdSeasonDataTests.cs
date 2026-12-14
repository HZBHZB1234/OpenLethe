using OpenLethe.Server;
using OpenLethe.Server.MirrorDungeon.Data;
using OpenLethe.Server.MirrorDungeon.Rules;

// Issue #2 (PortableLethe#2): the mirror dungeon read a pinned mirrordungeon-07 file - which the
// 1.121.0 client no longer ships - so MdShopTable came back empty (no gift/skill slots, free heals,
// free formation swaps) and the flat-layout gift grouping left MdEgoData at 46 of the 476 gifts the
// season can hand out (keyword refreshes matched nothing, the compendium was short).
// RNG uses Random.Shared - assert structure, and only where the draw is forced (see
// MdThemeDataTests' note).
public class MdSeasonDataTests
{
    private static DungeonEgoGiftDropPool SeasonPool() =>
        MdThemeData.DropPools().First(p => p.dungeonId == StartRunRules.CurrentDungeonId);

    [Fact]
    public void DungeonTable_IsTheCurrentSeasonsFile()
    {
        // Both seasons are in the fixture, so this pins WHICH one the shop reads.
        var rows = SeasonTables.Load<MdDungeonInfo>("mirrordungeon", "mirrordungeon-{0:00}-extreme.json");
        Assert.Single(rows);
        Assert.Equal(StartRunRules.CurrentDungeonId, rows[0].id);
    }

    [Fact]
    public void ShopTable_CarriesTheRetailSlotsAndPrices()
    {
        Assert.Equal(4, MdShopTable.GiftSlots(false));
        Assert.Equal(7, MdShopTable.GiftSlots(true));
        Assert.Equal(1, MdShopTable.UpgradeSlots(false));
        Assert.Equal(2, MdShopTable.UpgradeSlots(true));
        Assert.Equal(0, MdShopTable.UpgradeTicketSlots(false));
        Assert.Equal(1, MdShopTable.UpgradeTicketSlots(true));

        Assert.Equal(100, MdShopTable.Heal(0)!.price);
        Assert.Equal(100, MdShopTable.Heal(1)!.price);
        Assert.Equal(100, MdShopTable.Heal(2)!.price);
        Assert.Equal(100, MdShopTable.ChangeFormationPrice);
        Assert.Equal(3, MdShopTable.ChangeFormationCount);
        Assert.Equal(1, MdShopTable.ShopChangeFormationCount(false));
        Assert.Equal(75, MdShopTable.KeywordRefreshCostAdder);
        Assert.NotEmpty(MdShopTable.RestingEvent.heal);
    }

    [Fact]
    public void ShopPool_EveryGiftResolvesToATableRow()
    {
        var pool = SeasonPool();
        Assert.NotEmpty(pool.egoGifts);
        Assert.DoesNotContain(pool.egoGifts, id => MdEgoData.GetById(id) is null);

        var shopPool = new MdThemePool().ShopEgoGiftsPool(MdThemeData.AllThemes().First().id, 0);
        Assert.NotEmpty(shopPool);
        Assert.DoesNotContain(shopPool, id => MdEgoData.GetById(id) is null);
    }

    [Fact]
    public void GiftTable_HoldsRowsOnlyOtherGiftFilesDefine()
    {
        // 9242 lives in the md7 season file, 9991 is a Vestige material, 9009 is redefined (without
        // a price or keyword) by the old ego-gift-a1c5p3 chapter table - all three must answer with
        // the real row, not with the older table's stub.
        Assert.Equal(4, MdEgoData.DetermineEgoTier(9242));
        Assert.Equal(1, MdEgoData.DetermineEgoTier(9991));
        Assert.True(MdEgoData.GetById(9009)!.price > 0);
        Assert.Equal("Combustion", MdEgoData.GetById(9009)!.keyword);
    }

    [Fact]
    public void RecordIds_AreTheSeasonsObtainableGifts()
    {
        var pool = SeasonPool();
        var vestiges = Enumerable.Range(9991, 5).Select(id => (long)id).ToList();
        var expected = pool.egoGifts.Concat(pool.excludeEgoGifts).Concat(pool.globalExcludeEgoGifts)
            .Concat(vestiges)
            .Where(id => MdEgoData.GetById(id) is not null)
            .ToHashSet();

        var record = MdEgoData.RecordIds();

        Assert.True(expected.SetEquals(record), "the compendium must be exactly the season's obtainable set");
        Assert.Equal(record.Count, record.Distinct().Count());
        // The whole season pool, not the 46 rows the flat grouping left behind (476 on 1.121.0).
        Assert.True(record.Count > 400, $"the compendium has only {record.Count} gifts");

        Assert.Contains(9205, record);       // hard-only: excludeEgoGifts, excludeTargetIdxList [0]
        Assert.DoesNotContain(9242, record); // md7 leftover, MD8's pools never mention it
        Assert.All(vestiges, id => Assert.Contains(id, record)); // fusion materials, never dropped
    }

    [Fact]
    public void KeywordRefresh_FillsItsShareWithOnKeywordGifts()
    {
        var pool = new MdThemePool();
        var onKeyword = MdEgoData.AllIds().Count(id => MdEgoData.GetById(id)?.keyword == "Burst");
        Assert.True(onKeyword >= 5, $"only {onKeyword} Burst gifts in the table");

        var theme = MdThemeData.AllThemes().First(t => pool.ShopEgoGiftsPool(t.id, 0).Count(id => MdEgoData.GetById(id)?.keyword == "Burst") >= 5);
        var picked = pool.SelectRandomShopEgos(theme.id, 9, 0, "Burst", null, 1.0, 0);

        Assert.Equal(5, picked.Count(id => MdEgoData.GetById(id)?.keyword == "Burst")); // div_ceil(9, 2)
        Assert.Equal(9, picked.Count);
    }

    [Fact]
    public void FloorTables_ComeFromTheSeasonFile()
    {
        // The same file carries the enemy-buff pools, the floor constraints and the exit rewards;
        // all three were empty while the read pointed at the absent season.
        Assert.NotEmpty(MdEnemyBuffPool.ForFloor(0));
        Assert.NotEmpty(MdConstraints.ForFloor(10));
        Assert.NotEmpty(MdExitRewardTable.All);
    }
}
