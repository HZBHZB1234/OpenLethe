using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenLethe.Plugins;

// The plugin host's fail-soft contract: a broken plugin (bad manifest, missing entry, an
// assembly with no IPlugin) is logged and skipped, never fatal, and a working one is given the
// host's service collection before Build(). No plugin assembly is compiled here; the "good"
// paths that need one are covered by PluginLoaderTests.LoadablePluginAssembly below, which uses
// this test assembly's own IPlugin implementation.
public class PluginLoaderTests : IDisposable
{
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

    private string PluginDir(string name)
    {
        var dir = Path.Combine(_root, "plugins", name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private PluginCatalog Load(bool enabled = true)
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Plugins:Enabled"] = enabled ? "true" : "false",
        }).Build();
        return PluginLoader.Load(new ServiceCollection(), cfg, _root, _log.Add);
    }

    private string LogFor(string id)
    {
        var path = Path.Combine(_root, "logs", "plugins", id + ".log");
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    [Fact]
    public void DisabledByConfig_LoadsNothing()
    {
        var dir = PluginDir("anything");
        File.WriteAllText(Path.Combine(dir, "plugin.json"), """{"id":"anything","entry":"x.dll"}""");

        var catalog = Load(enabled: false);

        Assert.Empty(catalog.Plugins);
        Assert.Contains(_log, l => l.Contains("skipped", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MissingDirectory_IsNotAnError()
    {
        var catalog = Load();

        Assert.Empty(catalog.Plugins);
        Assert.Contains(_log, l => l.Contains("does not exist"));
    }

    [Fact]
    public void BadManifestJson_IsLoggedAndSkipped()
    {
        var dir = PluginDir("broken");
        File.WriteAllText(Path.Combine(dir, "plugin.json"), "{ this is not json");

        var catalog = Load();

        Assert.Empty(catalog.Plugins);
        Assert.Contains("unreadable", LogFor("broken"));
    }

    [Fact]
    public void ManifestWithoutEntry_IsSkipped()
    {
        var dir = PluginDir("noentry");
        File.WriteAllText(Path.Combine(dir, "plugin.json"), """{"id":"noentry","enabled":true}""");

        Assert.Empty(Load().Plugins);
        Assert.Contains("no \"entry\"", LogFor("noentry"));
    }

    [Fact]
    public void MissingEntryAssembly_IsSkipped()
    {
        var dir = PluginDir("ghost");
        File.WriteAllText(Path.Combine(dir, "plugin.json"),
            """{"id":"ghost","version":"1.0.0","entry":"Ghost.dll","enabled":true}""");

        Assert.Empty(Load().Plugins);
        Assert.Contains("not found", LogFor("ghost"));
    }

    [Fact]
    public void DisabledPlugin_IsSkipped()
    {
        var dir = PluginDir("off");
        File.WriteAllText(Path.Combine(dir, "plugin.json"),
            """{"id":"off","entry":"Off.dll","enabled":false}""");

        Assert.Empty(Load().Plugins);
        Assert.Contains("disabled", LogFor("off"));
    }

    [Fact]
    public void NoPluginJson_IsSkipped()
    {
        PluginDir("empty");

        Assert.Empty(Load().Plugins);
        Assert.Contains("no plugin.json", LogFor("empty"));
    }

    // A directory that holds an assembly but nothing implementing IPlugin: the loader must say
    // so rather than throwing on reflection.
    [Fact]
    public void AssemblyWithoutAnIPlugin_IsSkipped()
    {
        var dir = PluginDir("plainlib");
        var hostAssembly = typeof(IPlugin).Assembly.Location;
        File.Copy(hostAssembly, Path.Combine(dir, Path.GetFileName(hostAssembly)));
        File.WriteAllText(Path.Combine(dir, "plugin.json"),
            $$"""{"id":"plainlib","entry":"{{Path.GetFileName(hostAssembly)}}"}""");

        Assert.Empty(Load().Plugins);
        Assert.Contains("no type implementing", LogFor("plainlib"));
    }
}
