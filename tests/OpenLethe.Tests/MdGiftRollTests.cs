using OpenLethe.Server;
using OpenLethe.Server.MirrorDungeon.Data;
using OpenLethe.Server.MirrorDungeon.Model;
using OpenLethe.Server.MirrorDungeon.Rules;
using OpenLethe.Server.Wire;

namespace OpenLethe.Tests;

public class MdGiftRollTests
{
    private sealed class FixedRandom(int ticket, double fraction = 0) : Random
    {
        public override int Next(int maxValue) => Math.Min(ticket, maxValue - 1);
        public override double NextDouble() => fraction;
    }

    [Theory]
    [InlineData(104)]
    [InlineData(204)]
    [InlineData(304)]
    public void ShopBonus_ShiftsOneBandAndCapsAtSix(long id)
    {
        var run = new Run { StartBuffsChosen = true };
        Assert.False(StartBuffEffects.HasHighTierShopBonus(run));
        run.StartBuffIds.Add(id);
        Assert.True(StartBuffEffects.HasHighTierShopBonus(run));
        foreach (var keyword in new[] { true, false })
        {
            for (var f = 0; f < 4; f++)
                Assert.Equal(MdGiftRolls.ShopWeights(f + 1, false, keyword).ToArray(),
                    MdGiftRolls.ShopWeights(f, true, keyword).ToArray());
            Assert.Equal(MdGiftRolls.ShopWeights(4, true, keyword).ToArray(),
                MdGiftRolls.ShopWeights(14, true, keyword).ToArray());
            Assert.NotEqual(MdGiftRolls.ShopWeights(4, false, keyword).ToArray(),
                MdGiftRolls.ShopWeights(4, true, keyword).ToArray());
        }
    }

    [Fact]
    public void AllBands_TierTicketsAreIndependentOfBucketSize()
    {
        // Enumerating all 10,000 tickets tests the entire CDF rather than a few seeded samples.
        long[] ids = [9002, 9003, 9004, 9001, 9011, 9084]; // three I, one each II-IV
        for (int i = 0; i < 15; i++)
        {
            var floor = i < 12 ? Math.Min(i % 6, 4) : i - 11;
            var weights = i < 12 ? MdGiftRolls.ShopWeights(floor, i % 6 == 5, i >= 6)
                : MdGiftRolls.BattleWeights(floor);
            Assert.Equal(10000, weights.ToArray().Sum());
            int[] actual = new int[4];
            for (int t = 0; t < 10000; t++)
            {
                var id = Assert.Single(MdGiftRolls.Draw(ids, 1, floor, weights, null, null, new FixedRandom(t)));
                actual[MdEgoData.DetermineEgoTier(id)!.Value - 1]++;
            }
            Assert.Equal(weights.ToArray(), actual);
        }
    }

    [Fact]
    public void PhysicalFloorOverridesBonus_EmptyBucketsAndRareBoundary()
    {
        long[] pool = [9011, 9011, 9084, 9083, 9799, 9800, 999999];
        var weights = MdGiftRolls.ShopWeights(1, true, false);
        Assert.Equal(new long[] { 9011 }, MdGiftRolls.Draw(pool, 5, 1, weights, null, null, new FixedRandom(0)));
        Assert.Equal(new long[] { 9083, 9011, 9084 }, MdGiftRolls.Draw(pool, 5, 2, weights, null, null, new FixedRandom(93)));
        Assert.Equal(new long[] { 9011, 9084 }, MdGiftRolls.Draw(pool, 5, 2, weights, null, null, new FixedRandom(94)));
        Assert.Empty(MdGiftRolls.Draw([9084], 1, 1, weights, null, null, new FixedRandom(0)));
    }

    [Fact]
    public void SameTier_KeywordAndThemeBoostTheMatchingIdOnly()
    {
        var weights = MdGiftRolls.ShopWeights(0, false, true);
        long Pick(string? keyword, long[] up, double fraction) =>
            MdGiftRolls.Draw([9002, 9013], 1, 0, MdGiftRolls.ShopWeights(0, false, true),
                keyword, up, new FixedRandom(0, fraction)).Single();
        Assert.Equal(9002, Pick("None", [], .4));
        Assert.Equal(9013, Pick(null, [9013], .4));  // 1 : 3
        var legacy = MdGiftRolls.Draw([9005, 9001], 1, 0, weights, null,
            [9051, 9048, 9001, 9066], new FixedRandom(0, .4));
        Assert.Equal(9005, Assert.Single(legacy));
        Assert.Equal(9002, Pick("Burst", [], .04)); // no guaranteed keyword
        Assert.Equal(9013, Pick("Burst", [], .10)); // 1 : 12.5
        Assert.Equal(9013, Pick("Burst", [9013], .04));
        Assert.Equal(2, MdGiftRolls.Draw([9002, 9013], 3, 0, weights, "Burst", null, new Random(4)).Count);
    }

    [Fact]
    public void RateUps_RespectThemeOverridesAndAreSavedWithTheSelectedPack()
    {
        var pack = new ThemeStatic { id = 991122, egoGiftPool = [9001, 9002, 9003, 9004],
            specificEgoGiftPool = [9013], specificEgoGiftForUpegsProbs = [1, 0, 0, 0] };
        var pool = new MdThemePool([pack]);
        var picks = pool.RateUpGifts(pack.id, 1, new Random(8));
        Assert.Equal(9013, picks[0]);
        Assert.Equal(4, picks.Distinct().Count());
        pack.excludeSpecificEgoGiftFromUpEgs = true;
        Assert.DoesNotContain(9013L, pool.RateUpGifts(pack.id, 1, new Random(8)));
        var run = new Run();
        run.ThemePools.Add(new ThemePool { Idx = 0, Tfid = 1001, Upegs = picks });
        MapGenerator.GenerateFloor(run, 1001, 0);
        Assert.Equal(picks, Assert.Single(run.ThemeFloors).Upegs);
    }

    [Fact]
    public void RefreshShop_UsesServerNodeFloorEvenWithStalePositionAndLevelAdders()
    {
        var run = new Run { Cost = 500, Idx = 1 };
        run.Floor.Current = new CurrentPosition { Nid = 301, F = 0 };
        run.Floor.Nodes.Add(new MapNode { Nid = 301, F = 2, E = 10 });
        var pack = new ThemeStatic { id = 990123, egoGiftPool = [9084] };
        run.ThemeFloors.Add(new ThemeFloor { F = 2, Idx = 1, Tfid = pack.id });
        var candidates = new MdThemePool([pack]).ShopEgoGiftsPool(pack.id, 1);
        Assert.Contains(9084L, candidates);
        run.Gifts.Items.AddRange(candidates.Where(id => id != 9084).Select(id => new EgoGift { Id = id }));
        run.Shop.Slots.Add(new ShopSlotState { T = "eg", S = 1, Id = 9001 });
        ShopRules.RefreshShop(run, "None", [pack]);
        Assert.Equal(9084, Assert.Single(run.Shop.Slots).Id);
        Assert.Contains(run.Gifts.Items, g => g.Id == 9188); // the owned pool includes Pre-order Discount
        Assert.Equal(490, run.Cost); // regular refresh is discounted from 15 to 10
    }

    [Fact]
    public void IncompleteRefresh_PreservesShelfAndFreeRefresh()
    {
        var run = new Run { Cost = 500 };
        run.Shop.Fre = 1;
        run.Shop.Slots.AddRange([new() { T = "eg", S = 1, Id = 9002 }, new() { T = "eg", S = 1, Id = 9001 }]);
        var all = new MdThemePool().ShopEgoGiftsPool(1001, 0);
        run.Gifts.Items.AddRange(all.Where(id => id != 9003).Select(id => new EgoGift { Id = id }));
        ShopRules.RefreshShop(run, "None");
        Assert.Equal(new long[] { 9002, 9001 }, run.Shop.Slots.Select(s => s.Id));
        Assert.Equal((500L, 1L, 0L), (run.Cost, run.Shop.Fre, run.Shop.Rc));
    }

    [Theory]
    [InlineData(.749, .199, "GetEgogift,GetBattleRewardCase")]
    [InlineData(.75, .199, "GetBattleRewardCase")]
    [InlineData(.749, .2, "GetEgogift")]
    [InlineData(.75, .2, "")]
    public void AbnoBattle_RollsSeparateRewardsFromEncounterTable(double gift, double card, string expected)
    {
        var run = ExitBattle(5, 1, gift, card);
        Assert.Equal(expected, string.Join(",", run.RewardEvents.Select(e => e.Rt)));
        if (gift < .75) Assert.Equal(9001, Assert.Single(run.RewardEvents[0].Pool));
        if (card < .2) Assert.Equal(2, run.RewardEvents[^1].Sh);
    }

    [Fact]
    public void Battle_UsesMapFloorAndCurrentTheme_ConversionHappensOnClaim()
    {
        Assert.Empty(ExitBattle(1, 1, 0, .99).RewardEvents);
        Assert.Equal("GetBattleRewardCase", Assert.Single(ExitBattle(1, 1, 0, 0).RewardEvents).Rt);
        Assert.Empty(ExitBattle(2, 1, .99, .99, 9084).RewardEvents); // locked tier, no empty popup
        var run = ExitBattle(2, 2, .99, .99, 9084);
        Assert.Equal(9084, Assert.Single(Assert.Single(run.RewardEvents).Pool));
        run.Gifts.Items.Add(new EgoGift { Id = 9084 });
        RewardResolution.AcquireReward(run, [0]);
        Assert.Equal((9994L, 9084L), (run.Gifts.Items[^1].Id, run.Gifts.Items[^1].Oid));
    }

    private static Run ExitBattle(long encounter, long floor, double gift, double card, long id = 9001)
    {
        var run = new Run { Idx = 1 };
        run.Floor.Nodes.Add(new MapNode { Nid = 101, F = floor, E = encounter });
        var pack = new ThemeStatic { id = 991123, egoGiftPool = [id] };
        run.ThemeFloors.Add(new ThemeFloor { F = floor, Idx = 1, Tfid = pack.id });
        RewardEngine.ResolveNodeExit(run, new Currentnode { nid = 101 }, [], 1, new ChoiceEventData(),
            false, [], [], customThemes: [pack], encounterRoll: name => name == "GetEgogift" ? gift : card);
        return run;
    }
}
