using OpenLethe.Server;
using OpenLethe.Server.Extraction;
using OpenLethe.Server.Handlers;

/// Custom identities: the save editor only knows {id, characterId}, so the text and the artwork have
/// to come from the mod folder that declares the id. Hermetic - every case builds its own fake mod
/// tree under a temporary root.
public class ModContentTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ol-mods-" + Guid.NewGuid().ToString("N")[..8]);

    public ModContentTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        ModContent.ResetForTests();
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // --- fixture ---------------------------------------------------------------

    private string ModsRoot => Path.Combine(_root, "modfiles", "Lethe", "mods");

    private LocalPaths Paths => new()
    {
        ContentRoot = _root,
        DbPath = Path.Combine(_root, "data", "openlethe.db"),
        StaticDataDir = Path.Combine(_root, "static"),
        ModFilesDir = Path.Combine(_root, "modfiles"),
        GameDir = "",
    };

    private string Write(string relative, string text)
    {
        var path = Path.Combine(ModsRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    /// A PNG header (signature + IHDR) of the given size: enough for the artwork path, which serves
    /// the bytes as they are and only reads the dimensions out of the header.
    private string WritePng(string relative, int width, int height)
    {
        var path = Path.Combine(ModsRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var bytes = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        bytes.AddRange([0x00, 0x00, 0x00, 0x0D]);                       // IHDR length
        bytes.AddRange("IHDR"u8.ToArray());
        bytes.AddRange(BigEndian(width));
        bytes.AddRange(BigEndian(height));
        bytes.AddRange([0x08, 0x06, 0x00, 0x00, 0x00]);                 // depth, colour, deflate, filter, interlace
        bytes.AddRange([0x00, 0x00, 0x00, 0x00]);                       // CRC (never verified here)

        File.WriteAllBytes(path, bytes.ToArray());
        return path;
    }

    private static byte[] BigEndian(int value) =>
    [
        (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value,
    ];

    private static readonly DashboardText.Source English =
        new("en", "English", "official", "", "EN_");

    private static readonly DashboardText.Source ChinesePack =
        new("LLC_zh-CN", "LLC_zh-CN", "lang", "", "");

    private static readonly DashboardText.Source Japanese =
        new("jp", "日本語", "official", "", "JP_");

    /// A locale file keyed by id, the shape mods use. Built by substitution rather than a raw
    /// interpolated string: the JSON's own "}}" would read as an interpolation delimiter.
    private static string LocaleJson(long id, string name, string title) =>
        """{"$ID$":{"name":"$NAME$","title":"$TITLE$"}}"""
            .Replace("$ID$", id.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Replace("$NAME$", name)
            .Replace("$TITLE$", title);

    private static string DefinitionJson(long id, long characterId) =>
        """{"list":[{"id":$ID$,"characterId":$CHAR$,"appearance":"x"}]}"""
            .Replace("$ID$", id.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Replace("$CHAR$", characterId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private void WriteIdentityMod(string mod = "Hiro-Identity", long id = 104970, long characterId = 4)
    {
        Write($"{mod}/custom_limbus_data/personality/Hiro.json", DefinitionJson(id, characterId));
        Write($"{mod}/custom_limbus_locale/EN/personalityList/Hiro.json",
            LocaleJson(id, "Nikaidou Hiro", "Nikaidou Hiro"));
        Write($"{mod}/custom_limbus_locale/zh-CN/personalityList/Hiro.json",
            LocaleJson(id, "二阶堂希罗", "<color=#ffffff>二阶堂希罗</color>"));
        WritePng($"{mod}/custom_sprites/profile_{id}.png", 633, 633);
        WritePng($"{mod}/custom_sprites/cg_{id}.png", 1920, 1080);
    }

    // --- discovery -------------------------------------------------------------

    [Fact]
    public void Root_IsTheModsFolderTheFrameworkPointsAt()
    {
        WriteIdentityMod();

        Assert.Equal(ModsRoot, ModContent.Root(Paths));
        Assert.Null(ModContent.Root(new LocalPaths
        {
            ContentRoot = _root,
            DbPath = Path.Combine(_root, "data", "database.db"),
            StaticDataDir = Path.Combine(_root, "static"),
            ModFilesDir = string.Empty,
            GameDir = "",
        }));
    }

    [Fact]
    public void Find_ReadsTheDefinitionTheLocalesAndTheSprites()
    {
        WriteIdentityMod();

        var entry = ModContent.Find(Paths, 104970);

        Assert.NotNull(entry);
        Assert.Equal(4, entry!.CharacterId);
        Assert.Equal("Hiro-Identity", entry.Mod);
        Assert.EndsWith("profile_104970.png", entry.ProfilePng);
        Assert.EndsWith("cg_104970.png", entry.CgPng);
        Assert.Equal(["EN", "zh-CN"], entry.Locales.Select(l => l.Key).OrderBy(k => k, StringComparer.Ordinal));
    }

    [Fact]
    public void Find_SaysNothingAboutAnIdNoModDeclares()
    {
        WriteIdentityMod();

        Assert.Null(ModContent.Find(Paths, 11633));
        Assert.Null(ModContent.Find(Paths, 0));
        Assert.Null(ModContent.Sprite(Paths, "identities", 11633));
    }

    [Fact]
    public void Sprite_IsTheCardPictureForAnIdentity_AndTheCgForAnEgo()
    {
        WriteIdentityMod();

        Assert.EndsWith("profile_104970.png", ModContent.Sprite(Paths, "identities", 104970));
        Assert.EndsWith("cg_104970.png", ModContent.Sprite(Paths, "egos", 104970));
        Assert.EndsWith("cg_104970.png", ModContent.Sprite(Paths, "ego", 104970));
    }

    [Fact]
    public void FirstModInOrdinalOrderWins_WhenTwoDeclareTheSameId()
    {
        WriteIdentityMod("A-First");
        WriteIdentityMod("B-Second");

        var entry = ModContent.Find(Paths, 104970);

        Assert.Equal("A-First", entry!.Mod);
        Assert.Contains($"{Path.DirectorySeparatorChar}A-First{Path.DirectorySeparatorChar}", entry.ProfilePng);
    }

    // --- text ------------------------------------------------------------------

    [Fact]
    public void Title_FollowsTheSelectedTextLanguage()
    {
        WriteIdentityMod();
        var entry = ModContent.Find(Paths, 104970)!;

        Assert.Equal("Nikaidou Hiro", DashboardModText.Title(entry, English));
        // A community pack is Chinese, and the mod ships a zh-CN file: that is the wording its users
        // expect, not the English one.
        Assert.Equal("二阶堂希罗", DashboardModText.Title(entry, ChinesePack));
    }

    [Fact]
    public void Title_StripsTheRichTextModAuthorsWrite()
    {
        WriteIdentityMod();
        var entry = ModContent.Find(Paths, 104970)!;

        // The zh-CN title is wrapped in <color=…>; the panel prints plain text.
        Assert.DoesNotContain("<color", DashboardModText.Title(entry, ChinesePack));
    }

    [Fact]
    public void Title_FallsBackToEnglish_WhenTheModHasNoSuchLanguage()
    {
        WriteIdentityMod();
        var entry = ModContent.Find(Paths, 104970)!;

        Assert.Equal("Nikaidou Hiro", DashboardModText.Title(entry, Japanese));
    }

    [Fact]
    public void Title_UsesTheNameWhenTheModHasNoTitle()
    {
        Write("NamesOnly/custom_limbus_locale/EN/personalityList/P.json",
            """{"15433":{"name":"Mon3tr","title":""}}""");

        var entry = ModContent.Find(Paths, 15433)!;

        Assert.Equal("Mon3tr", DashboardModText.Title(entry, English));
    }

    [Fact]
    public void Title_IsEmpty_WhenThereIsNoModAtAll() =>
        Assert.Equal("", DashboardModText.Title(null, English));

    // --- artwork ---------------------------------------------------------------

    [Fact]
    public void Extract_ServesAModsOwnPng_BeforeTouchingTheGameBundles()
    {
        WriteIdentityMod();
        var paths = Paths;

        var result = ArtworkExtractor.Extract(paths, "identities", 104970, "gacksung");

        Assert.NotNull(result);
        Assert.Equal(633, result!.Width);
        Assert.Equal(633, result.Height);
        Assert.EndsWith("profile_104970.png", result.BundlePath);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, result.Png.Take(4).ToArray());
    }

    [Fact]
    public void IsServablePng_RejectsWhatIsNotAPicture()
    {
        Write("Only/notes.txt", "not a picture at all, just some text");
        Assert.False(ModContent.IsServablePng(Path.Combine(ModsRoot, "Only", "notes.txt"), out _));
        Assert.False(ModContent.IsServablePng(null, out _));
        Assert.False(ModContent.IsServablePng(Path.Combine(ModsRoot, "missing.png"), out _));

        var png = WritePng("Only/ok.png", 4, 5);
        Assert.True(ModContent.IsServablePng(png, out var size));
        Assert.True(size > 8);
    }

    [Fact]
    public void Stamp_ChangesWhenAModIsInstalled()
    {
        WriteIdentityMod();
        var before = ModContent.Stamp(Paths);

        WriteIdentityMod("Later-Identity", 15433, 2);

        Assert.NotEqual(before, ModContent.Stamp(Paths));
    }

    [Fact]
    public void Stamp_IsEmpty_WithoutMods() =>
        Assert.Equal("", ModContent.Stamp(new LocalPaths
        {
            ContentRoot = _root,
            DbPath = Path.Combine(_root, "data", "database.db"),
            StaticDataDir = Path.Combine(_root, "static"),
            ModFilesDir = string.Empty,
            GameDir = "",
        }));
}
