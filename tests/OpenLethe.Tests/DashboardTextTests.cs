using OpenLethe.Server;
using OpenLethe.Server.Handlers;

/// The save editor's text languages: which sources are offered, which one is the default, and how
/// a table is read out of a source. Hermetic - every case builds its own fake game tree, so nothing
/// here depends on the machine having the game installed.
public class DashboardTextTests : IDisposable
{
    private readonly List<string> _roots = [];

    public void Dispose()
    {
        foreach (var root in _roots)
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // --- fixture ---------------------------------------------------------------

    private string NewRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "openlethe-text-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        _roots.Add(root);
        return root;
    }

    private static void Write(string path, string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json);
    }

    private static string LangDir(string gameDir, string lang) =>
        Path.Combine(gameDir, "LimbusCompany_Data", "Assets", "Resources_moved", "Localize", lang);

    private static string SetDir(string gameDir, string set) =>
        Path.Combine(gameDir, "LimbusCompany_Data", "lang", set);

    private static LocalPaths PathsFor(string gameDir, string? staticDir = null) => new()
    {
        ContentRoot = gameDir,
        DbPath = Path.Combine(gameDir, "data", "openlethe.db"),
        StaticDataDir = staticDir ?? Path.Combine(gameDir, "static"),
        ModFilesDir = Path.Combine(gameDir, "modfiles"),
        GameDir = gameDir,
    };

    private static string Personalities(string name) => $$"""
        {"dataList":[{"id":10101,"title":"LCB","name":"{{name}}"},{"id":10201,"title":"LCB","name":"second"}]}
        """;

    // --- discovery -------------------------------------------------------------

    [Fact]
    public void Sources_OffersOfficialLanguagesAndInstalledSets_ButNotRawTables()
    {
        var game = NewRoot();
        Write(Path.Combine(LangDir(game, "en"), "EN_Personalities.json"), Personalities("Yi Sang"));
        Write(Path.Combine(LangDir(game, "jp"), "JP_Personalities.json"), Personalities("イサン"));
        Write(Path.Combine(SetDir(game, "MyPack"), "Personalities.json"), Personalities("李箱"));
        // Not a translation: the client's raw table dump, its scratch dir, and a file that only
        // ends with the table name by coincidence.
        Write(Path.Combine(SetDir(game, "TextAsset"), "unlockcode-affected-personalities.json"), "{}");
        Write(Path.Combine(SetDir(game, "Temp"), "Personalities.json"), Personalities("x"));

        var sources = DashboardText.Sources(PathsFor(game));

        Assert.Equal(["en", "jp", "MyPack"], sources.Select(s => s.Id));
        Assert.Equal("official", sources[0].Kind);
        Assert.Equal("lang", sources[2].Kind);
    }

    [Fact]
    public void Sources_IsEmpty_WhenTheMachineHasNoGame()
    {
        // Both roots point at a directory that does not exist: no game, no mirrored localisation.
        var paths = new LocalPaths
        {
            ContentRoot = Path.Combine(Path.GetTempPath(), "openlethe-empty-" + Guid.NewGuid().ToString("N")[..8]),
            DbPath = Path.Combine(Path.GetTempPath(), "openlethe-empty.db"),
            StaticDataDir = Path.Combine(Path.GetTempPath(), "openlethe-empty-static-" + Guid.NewGuid().ToString("N")[..8]),
            ModFilesDir = string.Empty,
            GameDir = "",
        };

        Assert.Empty(DashboardText.Sources(paths));
        // ... and a name lookup still answers instead of throwing.
        var source = DashboardText.Find(paths, "jp");
        Assert.Equal("jp", source.Id);
        Assert.Empty(DashboardText.Personalities(source));
    }

    // --- default ---------------------------------------------------------------

    [Fact]
    public void Default_FollowsTheLaunchersLanguageConfig()
    {
        var game = NewRoot();
        Write(Path.Combine(LangDir(game, "en"), "EN_Personalities.json"), Personalities("Yi Sang"));
        Write(Path.Combine(SetDir(game, "MyPack"), "Personalities.json"), Personalities("李箱"));
        Write(Path.Combine(SetDir(game, "config.json")), """{"lang":"MyPack"}""");

        Assert.Equal("MyPack", DashboardText.DefaultId(PathsFor(game)));
    }

    [Fact]
    public void Default_IsEnglish_WhenTheConfigNamesSomethingMissing()
    {
        var game = NewRoot();
        Write(Path.Combine(LangDir(game, "en"), "EN_Personalities.json"), Personalities("Yi Sang"));
        Write(Path.Combine(SetDir(game, "config.json")), """{"lang":"Uninstalled"}""");

        Assert.Equal("en", DashboardText.DefaultId(PathsFor(game)));
    }

    // --- reading ---------------------------------------------------------------

    [Fact]
    public void Personalities_ReadInTheRequestedLanguage_WithSinnerNames()
    {
        var game = NewRoot();
        Write(Path.Combine(LangDir(game, "en"), "EN_Personalities.json"), Personalities("Yi Sang"));
        Write(Path.Combine(LangDir(game, "kr"), "KR_Personalities.json"), Personalities("이상"));
        var paths = PathsFor(game);

        var korean = DashboardText.Personalities(DashboardText.Find(paths, "kr"));
        Assert.Equal(2, korean.Count);
        Assert.Equal("이상", korean[0].name);

        var sinners = DashboardText.SinnerNames(korean);
        Assert.Equal("이상", sinners[1]);
        Assert.Equal("second", sinners[2]);
    }

    [Fact]
    public void Find_UnknownLanguage_FallsBackToEnglish()
    {
        var game = NewRoot();
        Write(Path.Combine(LangDir(game, "en"), "EN_Personalities.json"), Personalities("Yi Sang"));
        AddJapanese(game);

        var source = DashboardText.Find(PathsFor(game), "klingon");

        Assert.Equal("en", source.Id);
        Assert.Equal("Yi Sang", DashboardText.Personalities(source)[0].name);
    }

    private static void AddJapanese(string game) =>
        Write(Path.Combine(LangDir(game, "jp"), "JP_Personalities.json"), Personalities("イサン"));

    [Fact]
    public void Find_NoLanguageAsked_ReturnsTheFirstAvailable()
    {
        var game = NewRoot();
        AddJapanese(game);
        Write(Path.Combine(LangDir(game, "en"), "EN_Personalities.json"), Personalities("Yi Sang"));

        Assert.Equal("en", DashboardText.Find(PathsFor(game), null).Id);
    }

    [Fact]
    public void OfficialLanguage_FallsBackToTheMirroredStaticCopy()
    {
        // The game directory has no localise tree at all, but StaticDataBootstrap mirrored English
        // into the static-data root: the editor still gets names.
        var game = NewRoot();
        var staticDir = Path.Combine(game, "static");
        Write(Path.Combine(staticDir, "Localize", "en", "EN_Personalities.json"), Personalities("Yi Sang"));

        var source = DashboardText.Find(PathsFor(game, staticDir), "en");

        Assert.Equal("Yi Sang", DashboardText.Personalities(source)[0].name);
    }

    // --- items -----------------------------------------------------------------

    [Fact]
    public void Items_MergeTheBaseTableAndTheSeasonAddenda()
    {
        var game = NewRoot();
        var dir = LangDir(game, "en");
        Write(Path.Combine(dir, "EN_Items.json"), """{"dataList":[{"id":2,"name":"Free Lunacy"},{"id":11,"name":"Enkephalin Module"}]}""");
        Write(Path.Combine(dir, "EN_Items-a1c6.json"), """{"dataList":[{"id":101,"name":"Extraction Ticket"}]}""");
        // Look-alikes that must not be merged: another table that merely starts with "Items".
        Write(Path.Combine(dir, "EN_ItemsX.json"), """{"dataList":[{"id":9999,"name":"Nope"}]}""");

        var items = DashboardText.Items(DashboardText.Find(PathsFor(game), "en"));

        Assert.Equal([2, 11, 101], items.Select(i => i.id).OrderBy(id => id));
        Assert.Equal("Extraction Ticket", items.Single(i => i.id == 101).name);
    }
}

