using System.Reflection;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace OpenLethe.Plugins;

/// Per-plugin log file: logs/plugins/&lt;id&gt;.log under the content root. Never throws - a
/// plugin that cannot even be logged must not take the server down.
internal sealed class PluginLog(string path, Action<string> host)
{
    public string Path { get; } = path;

    public void Write(string message)
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.AppendAllText(Path, $"[{DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture)}] {message}{Environment.NewLine}");
        }
        catch
        {
            // Logging is best-effort: a locked/read-only log directory is not fatal.
        }
        host($"[plugin] {message}");
    }
}

/// A plugin whose ConfigureServices already ran. MapEndpoints runs after Build().
public sealed class LoadedPlugin
{
    private readonly PluginLoadContext _context;

    internal LoadedPlugin(string id, string directory, string assemblyPath, IPlugin instance,
        PluginLoadContext context, PluginLog log)
    {
        Id = id;
        Directory = directory;
        AssemblyPath = assemblyPath;
        Instance = instance;
        _context = context;
        Log = log;
    }

    public string Id { get; }
    public string Directory { get; }
    public string AssemblyPath { get; }
    public IPlugin Instance { get; }
    internal PluginLog Log { get; }

    /// Forget the plugin's assemblies. The host unloads once no references are left.
    public void Unload()
    {
        try { _context.Unload(); }
        catch (InvalidOperationException) { /* already unloading */ }
    }
}

/// Everything loaded this run. Registered as a singleton, mapped once after Build().
public sealed class PluginCatalog : IDisposable
{
    private readonly List<LoadedPlugin> _plugins = new();

    internal void Add(LoadedPlugin plugin) => _plugins.Add(plugin);

    public IReadOnlyList<LoadedPlugin> Plugins => _plugins;

    /// Calls MapEndpoints on every loaded plugin. A throwing plugin is logged and skipped; its
    /// already-mapped routes stay (they were registered before the throw), the rest run anyway.
    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        foreach (var plugin in _plugins)
        {
            try
            {
                plugin.Instance.MapEndpoints(app);
                plugin.Log.Write($"{plugin.Id}: endpoints mapped");
            }
            catch (Exception e)
            {
                plugin.Log.Write($"{plugin.Id}: MapEndpoints failed, plugin's routes may be missing: {e}");
            }
        }
    }

    public void Dispose()
    {
        foreach (var plugin in _plugins) plugin.Unload();
        _plugins.Clear();
    }
}

/// Finds and loads plugins. Config: Plugins:Enabled (default true), Plugins:Dir (default
/// "plugins", relative to the content root). Layout: &lt;dir&gt;/&lt;id&gt;/plugin.json + the
/// assembly. Each directory is one plugin; a broken one is logged and skipped.
public static class PluginLoader
{
    public static PluginCatalog Load(
        IServiceCollection services, IConfiguration cfg, string contentRoot, Action<string> log)
    {
        var catalog = new PluginCatalog();

        if (!cfg.GetValue("Plugins:Enabled", true))
        {
            log("[plugin] Plugins:Enabled=false, plugin loading skipped");
            return catalog;
        }

        string root;
        try
        {
            var configured = cfg["Plugins:Dir"];
            if (string.IsNullOrWhiteSpace(configured)) configured = "plugins";
            root = System.IO.Path.IsPathRooted(configured)
                ? configured
                : System.IO.Path.Combine(contentRoot, configured);
        }
        catch (Exception e)
        {
            log($"[plugin] invalid Plugins:Dir configuration: {e.Message}");
            return catalog;
        }

        if (!System.IO.Directory.Exists(root))
        {
            log($"[plugin] plugin directory '{root}' does not exist; no plugins loaded");
            return catalog;
        }

        string[] dirs;
        try
        {
            dirs = System.IO.Directory.EnumerateDirectories(root)
                .OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception e)
        {
            log($"[plugin] cannot enumerate '{root}': {e.Message}");
            return catalog;
        }

        foreach (var dir in dirs)
        {
            // One plugin must never be able to stop the loop or the server.
            try
            {
                LoadOne(dir, contentRoot, services, cfg, catalog, log);
            }
            catch (Exception e)
            {
                log($"[plugin] '{System.IO.Path.GetFileName(dir)}' failed to load: {e}");
            }
        }

        log($"[plugin] {catalog.Plugins.Count} plugin(s) loaded from '{root}'");
        return catalog;
    }

    private static void LoadOne(
        string dir, string contentRoot, IServiceCollection services, IConfiguration cfg,
        PluginCatalog catalog, Action<string> log)
    {
        var dirName = System.IO.Path.GetFileName(dir);
        var manifestPath = System.IO.Path.Combine(dir, "plugin.json");
        var logPath = System.IO.Path.Combine(contentRoot, "logs", "plugins", SafeFileName(dirName) + ".log");
        var pluginLog = new PluginLog(logPath, log);

        if (!File.Exists(manifestPath))
        {
            pluginLog.Write($"{dirName}: no plugin.json, skipped");
            return;
        }

        PluginManifest? manifest;
        try
        {
            manifest = PluginManifest.Read(manifestPath);
        }
        catch (Exception e)
        {
            pluginLog.Write($"{dirName}: plugin.json is unreadable ({e.Message}), skipped");
            return;
        }

        var id = string.IsNullOrWhiteSpace(manifest?.Id) ? dirName : manifest!.Id.Trim();
        if (manifest is null)
        {
            pluginLog.Write($"{dirName}: plugin.json is empty, skipped");
            return;
        }

        if (!manifest.IsEnabled)
        {
            pluginLog.Write($"{id}: disabled in plugin.json, skipped");
            return;
        }

        var entry = manifest.Entry;
        if (string.IsNullOrWhiteSpace(entry))
        {
            pluginLog.Write($"{id}: plugin.json has no \"entry\" assembly, skipped");
            return;
        }

        var assemblyPath = System.IO.Path.IsPathRooted(entry)
            ? entry
            : System.IO.Path.Combine(dir, entry.Replace('/', System.IO.Path.DirectorySeparatorChar));

        if (!File.Exists(assemblyPath))
        {
            pluginLog.Write($"{id}: entry assembly '{assemblyPath}' not found, skipped");
            return;
        }

        PluginLoadContext context;
        IPlugin plugin;
        try
        {
            context = new PluginLoadContext(assemblyPath);
            var assembly = context.LoadFromAssemblyPath(assemblyPath);
            var type = FindPluginType(assembly);
            if (type is null)
            {
                pluginLog.Write($"{id}: no type implementing {nameof(IPlugin)} in '{assemblyPath}', skipped");
                context.Unload();
                return;
            }

            plugin = (IPlugin)Activator.CreateInstance(type)!;
        }
        catch (Exception e)
        {
            pluginLog.Write($"{id}: assembly load failed ({e.Message}), skipped");
            return;
        }

        if (!string.Equals(plugin.Id, id, StringComparison.Ordinal))
            pluginLog.Write($"{id}: plugin reports Id '{plugin.Id}' (directory/manifest says '{id}')");

        try
        {
            plugin.ConfigureServices(services, cfg);
        }
        catch (Exception e)
        {
            // Its services may be half-registered, so do not map its endpoints either.
            pluginLog.Write($"{id}: ConfigureServices failed, plugin disabled for this run: {e}");
            context.Unload();
            return;
        }

        catalog.Add(new LoadedPlugin(id, dir, assemblyPath, plugin, context, pluginLog));
        pluginLog.Write($"{id}: loaded from '{assemblyPath}'");
    }

    private static Type? FindPluginType(Assembly assembly)
    {
        Type? found = null;
        foreach (var type in assembly.GetTypes())
        {
            if (type.IsAbstract || type.IsInterface) continue;
            if (!typeof(IPlugin).IsAssignableFrom(type)) continue;
            if (found is not null)
                throw new InvalidOperationException(
                    "more than one IPlugin implementation in the assembly: " + found.FullName + ", " + type.FullName);
            found = type;
        }
        return found;
    }

    /// The id becomes a file name; keep it inside the log directory whatever the manifest says.
    private static string SafeFileName(string name)
    {
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        var safe = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return safe.Length == 0 ? "plugin" : safe;
    }
}
