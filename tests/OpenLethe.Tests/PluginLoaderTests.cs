using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenLethe.Plugins;

// The plugin host's BepInEx-style contract: every *.dll under the plugin root is scanned
// recursively, every IPlugin inside it is instantiated, and anything that is not a usable
// plugin (native dll, no IPlugin, a throwing ConfigureServices, a duplicated id) is logged and
// skipped instead of taking the server down.
public class PluginLoaderTests : IDisposable
{
    private const string FixtureDll = "OpenLethe.TestPlugin.dll";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "openlethe-plugins-" + Guid.NewGuid().ToString("N"));

    private readonly List<string> _log = new();

    public void Dispose()
    {
        // A loaded plugin assembly holds its file open; leaking a temp dir beats failing a test.
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private string PluginRoot => Path.Combine(_root, "plugins");

    /// The loader tests copy this dll around; the test project references the fixture project,
    /// so it always sits next to the test assembly.
    private static string FixtureSource => Path.Combine(AppContext.BaseDirectory, FixtureDll);

    private string PlaceFixture(params string[] relativeDirectories)
    {
        var dir = relativeDirectories.Aggregate(PluginRoot, Path.Combine);
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, FixtureDll);
        File.Copy(FixtureSource, target, overwrite: true);
        return target;
    }

    private PluginCatalog Load(ServiceCollection? services = null, bool enabled = true)
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Plugins:Enabled"] = enabled ? "true" : "false",
        }).Build();
        return PluginLoader.Load(services ?? new ServiceCollection(), cfg, _root, _log.Add);
    }

    private string LogFor(string assemblyFile)
    {
        var path = Path.Combine(_root, "logs", "plugins", assemblyFile + ".log");
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    [Fact]
    public void DisabledByConfig_LoadsNothing()
    {
        PlaceFixture();

        var catalog = Load(enabled: false);

        Assert.Empty(catalog.Plugins);
        Assert.Contains(_log, l => l.Contains("skipped", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MissingDirectory_IsCreated()
    {
        Assert.False(Directory.Exists(PluginRoot));

        var catalog = Load();

        Assert.Empty(catalog.Plugins);
        Assert.True(Directory.Exists(PluginRoot));
        Assert.Contains(_log, l => l.Contains("created plugin directory"));
        Assert.Contains(_log, l => l.Contains("no *.dll found"));
    }

    // The install procedure is "drop the dll in plugins/, any depth": a nested directory must
    // still be found, and one assembly may host more than one plugin.
    [Fact]
    public void NestedDll_LoadsEveryPluginInTheAssembly()
    {
        PlaceFixture("deep", "nested");
        var services = new ServiceCollection();

        var catalog = Load(services);

        Assert.Equal(new[] { "fixture-one", "fixture-two" }, catalog.Plugins.Select(p => p.Id).OrderBy(x => x).ToArray());
        // ConfigureServices ran against the host's collection before Build().
        Assert.Contains(services, d => d.ServiceType.Name == "FixtureMarker");
        Assert.Contains("fixture-one: loaded from", LogFor("OpenLethe.TestPlugin.dll"));
        Assert.Contains(_log, l => l.Contains("2 plugin(s) loaded") && l.Contains("1 dll(s) scanned"));
    }

    [Fact]
    public void SameModTwice_KeepsOneIdAndLogsTheClash()
    {
        PlaceFixture("copy-a");
        PlaceFixture("copy-b");

        var catalog = Load();

        Assert.Equal(2, catalog.Plugins.Count);
        Assert.Contains("duplicate plugin id", LogFor(FixtureDll));
    }

    [Fact]
    public void ConfigureServicesThrows_IsSkipped()
    {
        PlaceFixture();

        var catalog = Load();

        Assert.DoesNotContain(catalog.Plugins, p => p.Id == "fixture-throws");
        Assert.Contains("ConfigureServices failed", LogFor(FixtureDll));
    }

    // A dll that is not managed at all (native library, satellite or a stray file) is a normal
    // find for a recursive scan and must not stop the other mods.
    [Fact]
    public void NotAManagedAssembly_IsSkipped()
    {
        PlaceFixture();
        Directory.CreateDirectory(PluginRoot);
        File.WriteAllText(Path.Combine(PluginRoot, "garbage.dll"), "definitely not a PE file");

        var catalog = Load();

        Assert.Equal(2, catalog.Plugins.Count);
        Assert.Contains(_log, l => l.Contains("not a managed assembly"));
    }

    [Fact]
    public void ManagedDllWithoutAnIPlugin_IsSkipped()
    {
        Directory.CreateDirectory(PluginRoot);
        // This test assembly has no IPlugin implementation (the fixture project holds those).
        File.Copy(Path.Combine(AppContext.BaseDirectory, "OpenLethe.Tests.dll"),
            Path.Combine(PluginRoot, "OpenLethe.Tests.dll"), overwrite: true);

        var catalog = Load();

        Assert.Empty(catalog.Plugins);
        Assert.Contains("no IPlugin implementation", LogFor("OpenLethe.Tests.dll"));
    }

    [Fact]
    public void HostContractCopy_IsSkipped()
    {
        Directory.CreateDirectory(PluginRoot);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "OpenLethe.PluginHost.dll"),
            Path.Combine(PluginRoot, "OpenLethe.PluginHost.dll"), overwrite: true);

        var catalog = Load();

        Assert.Empty(catalog.Plugins);
        Assert.Contains(_log, l => l.Contains("host contract assembly"));
    }

    // The only key still read from an optional plugin.json: false disables the directory.
    [Fact]
    public void DisabledFolderInManifest_IsSkipped()
    {
        var dir = Path.Combine(PluginRoot, "off");
        PlaceFixture("off");
        File.WriteAllText(Path.Combine(dir, "plugin.json"), """{"id":"off","enabled":false}""");

        var catalog = Load();

        Assert.Empty(catalog.Plugins);
        Assert.Contains(_log, l => l.Contains("disabled in plugin.json"));
    }

    [Fact]
    public void BrokenManifest_OnlyWarnsAndStillLoads()
    {
        var dir = Path.Combine(PluginRoot, "broken");
        PlaceFixture("broken");
        File.WriteAllText(Path.Combine(dir, "plugin.json"), "{ this is not json");

        var catalog = Load();

        Assert.Equal(2, catalog.Plugins.Count);
        Assert.Contains(_log, l => l.Contains("unreadable"));
    }
}
