using OpenLethe.Server.Defaults;

namespace OpenLethe.Tests;

public class DefaultDataMemoizationTests
{
    [Fact]
    public void Builders_ReturnEqualContent_ButFreshListInstances()
    {
        var a = DefaultData.GetFormattedEgos();
        var b = DefaultData.GetFormattedEgos();

        Assert.NotSame(a, b);                       // fresh copy each call
        Assert.Equal(a.Count, b.Count);             // same content
        Assert.True(a.Count > 0);
        Assert.Equal(a[0].ego_id, b[0].ego_id);

        // Mutating the returned list must not affect the next call (cache intact).
        a.Clear();
        Assert.True(DefaultData.GetFormattedEgos().Count > 0);
    }

    [Fact]
    public void ChapterStateAndPersonalities_StillBuild()
    {
        Assert.NotEmpty(DefaultData.LoadMainChapterState());
        Assert.NotEmpty(DefaultData.GetFormattedPersonalities());
        Assert.NotEmpty(DefaultData.GetFormattedUserCodes());
        Assert.NotEmpty(DefaultData.GetDanteAbilityIds());
    }

    // The cache is process-wide, so editing a returned element must not change what the next
    // account (or the next call) sees - the admin panel does exactly that in place.
    [Fact]
    public void ReturnedElements_AreCopies_EditingThemLeavesTheCacheAlone()
    {
        var ego = DefaultData.GetFormattedEgos()[0];
        ego.gacksung = 0;
        ego.acquire_time = "mutated";

        var nextEgo = DefaultData.GetFormattedEgos()[0];
        Assert.Equal(4, nextEgo.gacksung);
        Assert.Equal(DefaultData.AcquireTime, nextEgo.acquire_time);

        var personality = DefaultData.GetFormattedPersonalities()[0];
        personality.level = 1;
        personality.gacksung_illust_type = 0;

        var nextPersonality = DefaultData.GetFormattedPersonalities()[0];
        Assert.Equal(DefaultData.DefaultPersonalityLevel, nextPersonality.level);
        Assert.Equal(1, nextPersonality.gacksung_illust_type);
    }
}
