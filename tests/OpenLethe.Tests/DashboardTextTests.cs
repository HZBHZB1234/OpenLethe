using System.Globalization;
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

    // --- season addenda --------------------------------------------------------
    //
    // The client keeps shipping new content in a seasonal sibling of the base table. Reading only the
    // exact file name made every newest identity and E.G.O nameless in the editor, which reads as a
    // bug in the panel rather than in the reader.

    [Fact]
    public void Personalities_MergeTheSeasonalAddendum()
    {
        var game = NewRoot();
        var dir = LangDir(game, "en");
        Write(Path.Combine(dir, "EN_Personalities.json"), Personalities("Yi Sang"));
        Write(Path.Combine(dir, "EN_Personalities-x1p1c1.json"),
            """{"dataList":[{"id":400025,"title":"Chick Class","name":"Yi Sang"}]}""");

        var rows = DashboardText.Personalities(DashboardText.Find(PathsFor(game), "en"));

        Assert.Equal([10101, 10201, 400025], rows.Select(r => r.id).OrderBy(id => id));
    }

    [Fact]
    public void Egos_MergeTheSeasonalAddendum()
    {
        var game = NewRoot();
        var dir = LangDir(game, "en");
        Write(Path.Combine(dir, "EN_Egos.json"), """{"dataList":[{"id":20101,"name":"Crow's Eye View"}]}""");
        Write(Path.Combine(dir, "EN_Egos-a1c9p3.json"),
            """{"dataList":[{"id":201011,"name":"Crow's Eye View (cinematic)"}]}""");
        // Must not be folded in: E.G.O gifts are a different table that merely starts the same way.
        Write(Path.Combine(dir, "EN_EGOgift_lcbcheckup-re.json"), """{"dataList":[{"id":9999,"name":"Nope"}]}""");

        var egos = DashboardText.Egos(DashboardText.Find(PathsFor(game), "en"));

        Assert.Equal([20101, 201011], egos.Select(e => e.id).OrderBy(id => id));
    }

    // --- per-id English fallback -----------------------------------------------
    //
    // A translation pack and the game it translates are separate downloads, so the pack lags a
    // banner behind. Those ids used to print as bare numbers in the editor.

    [Fact]
    public void PersonalitiesMerged_KeepsThePacksWording_AndFillsGapsFromEnglish()
    {
        var game = NewRoot();
        Write(Path.Combine(LangDir(game, "en"), "EN_Personalities.json"),
            """{"dataList":[{"id":10101,"title":"LCB Sinner","name":"Yi Sang"},{"id":10516,"title":"Heishou Pack","name":"Meursault"}]}""");
        Write(Path.Combine(SetDir(game, "MyPack"), "Personalities.json"),
            """{"dataList":[{"id":10101,"title":"罗盘","name":"李箱"}]}""");

        var paths = PathsFor(game);
        var rows = DashboardText.PersonalitiesMerged(paths, DashboardText.Find(paths, "MyPack"));

        Assert.Equal(2, rows.Count);
        Assert.Equal("罗盘", rows.Single(r => r.id == 10101).title);
        Assert.Equal("Heishou Pack", rows.Single(r => r.id == 10516).title);
    }

    [Fact]
    public void EgosMerged_KeepsThePacksWording_AndFillsGapsFromEnglish()
    {
        var game = NewRoot();
        Write(Path.Combine(LangDir(game, "en"), "EN_Egos.json"),
            """{"dataList":[{"id":20101,"name":"Crow's Eye View"},{"id":20811,"name":"Tears of the Tarnished Blood"}]}""");
        // A pack is only offered when it carries a name table; the E.G.O table is the thing under test.
        Write(Path.Combine(SetDir(game, "MyPack"), "Personalities.json"), Personalities("李箱"));
        Write(Path.Combine(SetDir(game, "MyPack"), "Egos.json"), """{"dataList":[{"id":20101,"name":"乌瞰刀"}]}""");

        var paths = PathsFor(game);
        var rows = DashboardText.EgosMerged(paths, DashboardText.Find(paths, "MyPack"));

        Assert.Equal("乌瞰刀", rows.Single(r => r.id == 20101).name);
        Assert.Equal("Tears of the Tarnished Blood", rows.Single(r => r.id == 20811).name);
    }

    [Fact]
    public void MergedTables_DoNotMutateTheCachedTables()
    {
        // ReadMany hands out fresh lists but caches the per-file parse, so merging must not write
        // into what the next request reads.
        var game = NewRoot();
        Write(Path.Combine(LangDir(game, "en"), "EN_Egos.json"), """{"dataList":[{"id":20101,"name":"A"}]}""");
        Write(Path.Combine(SetDir(game, "MyPack"), "Egos.json"), """{"dataList":[{"id":20101,"name":"B"}]}""");

        var paths = PathsFor(game);
        var pack = DashboardText.Find(paths, "MyPack");
        Assert.Single(DashboardText.EgosMerged(paths, pack));
        Assert.Single(DashboardText.EgosMerged(paths, pack));
    }

    // --- id -> sinner ----------------------------------------------------------

    [Theory]
    [InlineData(10101, 1)]
    [InlineData(11217, 12)]
    [InlineData(9999, 99)] // a guest identity, not one of the twelve
    public void SinnerOfIdentity_ReadsTheCharactersDigits(long id, long sinner) =>
        Assert.Equal(sinner, DashboardText.SinnerOfIdentity(id));

    [Theory]
    [InlineData(20101, 1)]    // five digits: 2 | 01 | 01
    [InlineData(20811, 8)]
    [InlineData(21211, 12)]
    [InlineData(201011, 1)]   // six digits (Battle Cinematic E.G.O): 2 | 01 | 011
    [InlineData(203011, 3)]
    [InlineData(205011, 5)]
    [InlineData(206011, 6)]
    [InlineData(211011, 11)]
    public void SinnerOfEgo_FollowsTheMagnitude(long id, long sinner) =>
        Assert.Equal(sinner, DashboardText.SinnerOfEgo(id));

    [Fact]
    public void StripMarkup_RemovesTheClientsRichText()
    {
        Assert.Equal("凯尔希", DashboardText.StripMarkup("""<color=#9ea77d><link="Kal'tsit">凯尔希</color></link>"""));
        Assert.Equal("二阶堂希罗", DashboardText.StripMarkup("二阶堂希罗"));
        Assert.Equal("", DashboardText.StripMarkup(null));
        Assert.Equal("", DashboardText.StripMarkup("   "));
    }

    // --- interface language ----------------------------------------------------

    [Theory]
    [InlineData("zh", "zh")]
    [InlineData("zh-CN", "zh")]
    [InlineData("zh-Hans", "zh")]
    [InlineData("zh-Hant", "zh")]
    [InlineData("en-US", "en")]
    [InlineData("ja-JP", "en")]
    [InlineData("", "en")]
    public void UiIdFor_MapsEveryTagOntoTheTwoThePanelHas(string tag, string expected) =>
        Assert.Equal(expected, DashboardText.UiIdFor(tag));

    [Fact]
    public void UiDefault_FollowsTheLaunchersTag()
    {
        var game = NewRoot();
        Write(Path.Combine(game, "launcher.json"), """{"ServerPort":5180,"Language":"en-US"}""");

        Assert.Equal(("en", "launcher"), DashboardText.UiDefault(PathsFor(game)));
    }

    [Fact]
    public void UiDefault_OfAuto_FollowsTheSystemCulture()
    {
        var game = NewRoot();
        Write(Path.Combine(game, "launcher.json"), """{"Language":"auto"}""");

        var expected = DashboardText.UiIdFor(CultureInfo.CurrentUICulture.Name.Length > 0
            ? CultureInfo.CurrentUICulture.Name
            : CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);

        Assert.Equal((expected, "auto"), DashboardText.UiDefault(PathsFor(game)));
    }

    /// The real install is flat: <root>\PortableLethe\server\OpenLethe.Server.exe with launcher.json
    /// one level up, so the content root does NOT contain it. Reading only the content root made the
    /// panel silently follow the system instead of the launcher on every installed machine.
    [Fact]
    public void UiDefault_ReadsTheLauncherOneLevelAboveAFlatInstall()
    {
        var root = NewRoot();
        var install = Path.Combine(root, "PortableLethe", "server");
        Directory.CreateDirectory(install);
        Write(Path.Combine(root, "PortableLethe", "launcher.json"), """{"Language":"en-US"}""");

        var paths = new LocalPaths
        {
            ContentRoot = install,
            DbPath = Path.Combine(root, "data", "openlethe.db"),
            StaticDataDir = Path.Combine(root, "static"),
            ModFilesDir = string.Empty,
            GameDir = Path.Combine(root, "game"),
        };

        Assert.Equal(("en", "launcher"), DashboardText.UiDefault(paths));
    }

    [Fact]
    public void UiDefault_PrefersTheFrameworksOwnRoot()
    {
        var root = NewRoot();
        var install = Path.Combine(root, "server");
        var framework = Path.Combine(root, "PortableLethe");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(framework);
        Write(Path.Combine(install, "launcher.json"), """{"Language":"zh-Hans"}""");
        Write(Path.Combine(framework, "launcher.json"), """{"Language":"en-US"}""");

        // PORTABLELETHE_ROOT is what the framework exports; it wins over the content root.
        var paths = new LocalPaths
        {
            ContentRoot = install,
            DbPath = Path.Combine(root, "data", "openlethe.db"),
            StaticDataDir = Path.Combine(root, "static"),
            ModFilesDir = string.Empty,
            GameDir = "",
            FrameworkRoot = framework,
        };

        Assert.Equal(("en", "launcher"), DashboardText.UiDefault(paths));
    }

    [Fact]
    public void UiDefault_WithoutALauncherFile_FollowsTheSystemCulture()
    {
        // Nested, so no parent of the candidates can hold a stray launcher.json.
        var root = NewRoot();
        var game = Path.Combine(root, "game");
        Directory.CreateDirectory(game);

        var (id, source) = DashboardText.UiDefault(PathsFor(game));

        Assert.Contains(id, new[] { "zh", "en" });
        Assert.Equal("system", source);
    }

    [Fact]
    public void UiDefault_OfAnUnreadableLauncher_StillAnswers()
    {
        var root = NewRoot();
        var game = Path.Combine(root, "game");
        Write(Path.Combine(game, "launcher.json"), "{ not json");

        var (id, _) = DashboardText.UiDefault(PathsFor(game));

        Assert.Contains(id, new[] { "zh", "en" });
    }

    // --- default text language, with provenance --------------------------------

    [Fact]
    public void Default_ReportsTheGameConfigAsItsSource()
    {
        var game = NewRoot();
        Write(Path.Combine(LangDir(game, "en"), "EN_Personalities.json"), Personalities("Yi Sang"));
        Write(Path.Combine(SetDir(game, "MyPack"), "Personalities.json"), Personalities("李箱"));
        Write(Path.Combine(SetDir(game, "config.json")), """{"lang":"MyPack"}""");

        Assert.Equal(("MyPack", "config"), DashboardText.Default(PathsFor(game)));
    }

    [Fact]
    public void Default_ReportsEnglish_WhenThereIsNoInstalledChoice()
    {
        var game = NewRoot();
        Write(Path.Combine(LangDir(game, "en"), "EN_Personalities.json"), Personalities("Yi Sang"));

        Assert.Equal(("en", "english"), DashboardText.Default(PathsFor(game)));
    }

    [Fact]
    public void Default_ReportsNone_WhenTheMachineHasNoLocalisation()
    {
        var paths = new LocalPaths
        {
            ContentRoot = Path.Combine(Path.GetTempPath(), "ol-no-game-" + Guid.NewGuid().ToString("N")[..8]),
            DbPath = Path.Combine(Path.GetTempPath(), "ol-no-game.db"),
            StaticDataDir = Path.Combine(Path.GetTempPath(), "ol-no-game-static-" + Guid.NewGuid().ToString("N")[..8]),
            ModFilesDir = string.Empty,
            GameDir = "",
        };

        Assert.Equal(("en", "none"), DashboardText.Default(paths));
    }
}

