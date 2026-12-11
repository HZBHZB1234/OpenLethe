using OpenLethe.Server;
using OpenLethe.Server.Extraction;

/// The decoded-artwork cache must not outlive the game content it came from: the panel never asks
/// for a refresh, so a stale PNG is served until someone deletes the directory by hand. These pin
/// the stamp (what counts as "the content changed") and the wipe.
public class ArtCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ol-artcache-" + Guid.NewGuid().ToString("N")[..8]);

    public ArtCacheTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        ArtCache.ResetVerificationForTests();
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private LocalPaths Paths => new()
    {
        ContentRoot = _root,
        DbPath = Path.Combine(_root, "data", "openlethe.db"),
        StaticDataDir = Path.Combine(_root, "static"),
        ModFilesDir = Path.Combine(_root, "modfiles"),
        GameDir = _root,
        StartupProgressPath = null,
    };

    private string CatalogFile => Path.Combine(_root, "LimbusCompany_Data", "StreamingAssets", "aa", "catalog.bin");

    private void WriteCatalog(byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(CatalogFile)!);
        File.WriteAllBytes(CatalogFile, bytes);
    }

    [Fact]
    public void Stamp_TracksTheInstallCatalog_SoAGameUpdateInvalidates()
    {
        WriteCatalog([1, 2, 3, 4]);
        var before = ArtCache.Stamp(Paths);
        Assert.Contains(CatalogFile, before);

        // Same length, different write time: a re-downloaded catalog of the same size must still
        // count as new content.
        File.SetLastWriteTimeUtc(CatalogFile, DateTime.UtcNow.AddMinutes(-30));
        Assert.NotEqual(before, ArtCache.Stamp(Paths));

        var changed = ArtCache.Stamp(Paths);
        WriteCatalog([1, 2, 3, 4, 5, 6]);
        Assert.NotEqual(changed, ArtCache.Stamp(Paths));
    }

    [Fact]
    public void Stamp_IncludesThePipelineVersion_SoAnEncoderChangeRebuilds()
    {
        WriteCatalog([1, 2, 3, 4]);

        Assert.StartsWith("pipeline=", ArtCache.Stamp(Paths));
        Assert.Contains($"pipeline={ArtCache.PipelineVersion}", ArtCache.Stamp(Paths));
    }

    [Fact]
    public void EnsureFresh_WipesStalePictures_ThenLeavesTheNewCacheAlone()
    {
        WriteCatalog([1, 2, 3, 4]);

        var stale = ArtCache.FileFor(Paths, "egos", 20101, "normal");
        Directory.CreateDirectory(Path.GetDirectoryName(stale)!);
        File.WriteAllBytes(stale, [1, 2, 3]);

        ArtCache.EnsureFresh(Paths);
        Assert.False(File.Exists(stale), "a picture decoded from other content must be dropped");
        Assert.True(File.Exists(Path.Combine(ArtCache.Root(Paths), ".stamp")));

        // A picture written after the wipe survives the next verification (same content).
        ArtCache.Write(Paths, "egos", 20101, "normal", [4, 5, 6]);
        ArtCache.ResetVerificationForTests();
        ArtCache.EnsureFresh(Paths);

        Assert.True(File.Exists(stale));
        Assert.Equal(new byte[] { 4, 5, 6 }, File.ReadAllBytes(stale));
    }

    [Fact]
    public void EnsureFresh_SecondRunAfterAContentChange_WipesAgain()
    {
        WriteCatalog([1, 2, 3, 4]);
        ArtCache.EnsureFresh(Paths);

        var picture = ArtCache.FileFor(Paths, "identities", 10101, "normal");
        ArtCache.Write(Paths, "identities", 10101, "normal", [9, 9, 9]);
        Assert.True(File.Exists(picture));

        // The game patches: the catalog is rewritten.
        WriteCatalog([7, 7, 7, 7, 7]);
        File.SetLastWriteTimeUtc(CatalogFile, DateTime.UtcNow.AddMinutes(5));

        ArtCache.ResetVerificationForTests();
        ArtCache.EnsureFresh(Paths);
        Assert.False(File.Exists(picture));
    }

    [Fact]
    public void Write_PutsTheFileWhereTheRouteReadsIt_UnderTheDatabaseDirectory()
    {
        var path = ArtCache.FileFor(Paths, "identities", 10101, "gacksung");

        Assert.Equal(Path.Combine(_root, "data", "art", "identities", "10101_gacksung.png"), path);

        ArtCache.Write(Paths, "identities", 10101, "gacksung", [1]);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Prewarm_AsksForTheSameVariantThePanelDoes()
    {
        // app.js gacksungIllust(): id % 100 === 1 -> 'normal', everything else -> 'gacksung'.
        Assert.Equal("normal", ArtPrewarm.VariantFor(10101));
        Assert.Equal("normal", ArtPrewarm.VariantFor(11201));
        Assert.Equal("gacksung", ArtPrewarm.VariantFor(10102));
        Assert.Equal("gacksung", ArtPrewarm.VariantFor(11216));
    }

    // ---------------------------------------------------------------- negative cache

    [Fact]
    public void Misses_RoundTrip_AndSurviveTheNextLaunch()
    {
        WriteCatalog([1, 2, 3, 4]);
        var stamp = ArtCache.EnsureFresh(Paths);
        Assert.Empty(ArtCache.LoadMisses(Paths, stamp));

        ArtCache.SaveMisses(Paths, stamp, [ArtCache.MissKey("egos", 201011, "normal")]);

        // A fresh process reads the same file: this is what makes the second launch cheap.
        var reloaded = ArtCache.LoadMisses(Paths, stamp);
        Assert.Single(reloaded);
        Assert.Contains("egos/201011_normal", reloaded);
        Assert.True(File.Exists(Path.Combine(ArtCache.Root(Paths), ".miss")));
    }

    [Fact]
    public void Misses_AreDroppedWithTheContent_SoANewBuildIsRescanned()
    {
        WriteCatalog([1, 2, 3, 4]);
        var stamp = ArtCache.EnsureFresh(Paths);
        ArtCache.SaveMisses(Paths, stamp, ["identities/1347000_gacksung"]);

        // The game patches: the catalog is rewritten, so whatever was unreachable may exist now.
        WriteCatalog([7, 7, 7, 7, 7]);
        File.SetLastWriteTimeUtc(CatalogFile, DateTime.UtcNow.AddMinutes(5));
        ArtCache.ResetVerificationForTests();

        var newStamp = ArtCache.EnsureFresh(Paths);
        Assert.NotEqual(stamp, newStamp);
        Assert.Empty(ArtCache.LoadMisses(Paths, newStamp));
        Assert.False(File.Exists(Path.Combine(ArtCache.Root(Paths), ".miss")),
            "the wipe must take the negative cache with it");
    }

    [Fact]
    public void ForgetMiss_DropsOnlyThePictureThatWasRetried()
    {
        WriteCatalog([1, 2, 3, 4]);
        var stamp = ArtCache.EnsureFresh(Paths);
        ArtCache.SaveMisses(Paths, stamp,
        [
            ArtCache.MissKey("egos", 201011, "normal"),
            ArtCache.MissKey("identities", 1347000, "gacksung"),
        ]);

        // The panel's ?refresh=1 retry: one picture gets another chance, the rest stay skipped.
        ArtCache.ForgetMiss(Paths, "egos", 201011, "normal");

        var left = ArtCache.LoadMisses(Paths, stamp);
        Assert.Single(left);
        Assert.Contains("identities/1347000_gacksung", left);
    }

    [Fact]
    public void Misses_AreBounded_SoAWeirdAccountCannotGrowTheFileForever()
    {
        WriteCatalog([1, 2, 3, 4]);
        var stamp = ArtCache.EnsureFresh(Paths);

        ArtCache.SaveMisses(Paths, stamp, Enumerable.Range(0, 2500).Select(i => $"identities/{i}_normal"));

        Assert.Equal(2000, ArtCache.LoadMisses(Paths, stamp).Count);
    }
}
