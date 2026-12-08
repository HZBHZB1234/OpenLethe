using OpenLethe.Server.Extraction;
using PortableLethe.UnityData;

/// The artwork path, end to end: catalog -> cached bundle -> decoded PNG.
///
/// Skipped when the machine has no game installation or the bundle was never downloaded - that is
/// an offline CI, not a failure. The tests exist because the catalog's *dependency chain* is easy to
/// get wrong: an asset location does not carry the bundle itself (see AddressablesCatalog.
/// ReadLocation), and without following the dependency only bundle keys resolve, which looks like
/// "the artwork is missing" rather than "the parser is wrong".
public class ArtworkTests
{
    private const string DefaultGameDir = @"C:\Program Files (x86)\Steam\steamapps\common\Limbus Company";

    private static string GameDir => Environment.GetEnvironmentVariable("LIMBUS_GAME_DIR") is { Length: > 0 } dir
        ? dir
        : DefaultGameDir;

    private static bool GameAvailable => Directory.Exists(GameDir);

    [SkippableFact]
    public void SpriteKey_ResolvesToACachedBundle_ThroughItsDependency()
    {
        Skip.IfNot(GameAvailable, "no game installation on this machine");

        var hits = UnityContentLocator.ResolveCached(GameDir, "Unit_EgoCG/20101_cg.png");

        Skip.If(hits.Count == 0, "the unit sprite bundle is not in the local Addressables cache");
        Assert.Contains("__data", hits[0].CachePath);
        Assert.True(hits[0].Size > 0);
    }

    [SkippableFact]
    public void EgoArtwork_DecodesToPng_AtTheTextureSize()
    {
        Skip.IfNot(GameAvailable, "no game installation on this machine");

        var result = ArtworkExtractor.Extract(GameDir, "egos", 20101, "normal");

        Skip.If(result is null, "the unit sprite bundle is not in the local Addressables cache");

        // PNG magic: 89 50 4E 47. The client ships this picture as a 1024x1024 texture.
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, result.Png.Take(4).ToArray());
        Assert.Equal(1024, result.Width);
        Assert.Equal(1024, result.Height);
        Assert.True(result.Png.Length > 100_000);
    }

    [SkippableFact]
    public void IdentityArtwork_UsesTheCardShapedInfoPicture()
    {
        Skip.IfNot(GameAvailable, "no game installation on this machine");

        // Unit_Info is the card art (332x512 for this id), not the 256x256 Unit_Profile render -
        // the same picture the official mirror serves as profile/10101_normal_info.png.
        var result = ArtworkExtractor.Extract(GameDir, "identities", 10101, "normal");

        Skip.If(result is null, "the unit sprite bundle is not in the local Addressables cache");

        Assert.Equal("10101_normal_info", result.TextureName);
        Assert.Equal(332, result.Width);
        Assert.Equal(512, result.Height);
    }

    [Fact]
    public void UnknownId_ExtractsNothing()
    {
        Assert.Null(ArtworkExtractor.Extract(GameDir, "egos", 999999, "normal"));
        Assert.Null(ArtworkExtractor.Extract(GameDir, "identities", 0, "normal"));
    }

    [Fact]
    public void CandidateKeys_FollowTheClientsNaming()
    {
        Assert.Equal(["Unit_EgoCG/20101_cg.png", "Unit_EgoCG/20101_e_cg.png"],
            ArtworkExtractor.CandidateKeys("egos", 20101, "normal"));

        Assert.Equal(
            ["Unit_Info/10101_gacksung_info.png", "Unit_Profile/10101_gacksung_profile.png",
             "Unit_Portrait/10101_portrait.png", "Unit_CG/10101_gacksung.png"],
            ArtworkExtractor.CandidateKeys("identities", 10101, "gacksung"));

        Assert.Equal("10101_normal_info", ArtworkExtractor.TextureNameFor("Unit_Info/10101_normal_info.png"));
    }
}
