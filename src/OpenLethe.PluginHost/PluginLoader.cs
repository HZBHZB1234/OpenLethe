using System.Reflection;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace OpenLethe.Plugins;

/// Per-assembly log file: logs/plugins/&lt;assembly file name&gt;.log under the content root.
/// Never throws - a plugin that cannot even be logged must not take the server down.
internal sealed class PluginLog(string path, Action<string> host)
{
    public string Path { get; } = path;

    public void Write(string message)
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.AppendAllText(Path, $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}");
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

    internal LoadedPlugin(string id, string assemblyPath, IPlugin instance,
        PluginLoadContext context, PluginLog log)
    {
        Id = id;
        AssemblyPath = assemblyPath;
        Directory = System.IO.Path.GetDirectoryName(assemblyPath) ?? "";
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

/// Finds and loads plugins the way BepInEx loads game mods: every *.dll under the plugin root
/// is tried, recursively, and whatever implements IPlugin inside it becomes a plugin. Dropping
/// a dll into plugins/ (or any sub-directory of it) is the whole install procedure - and the
/// directory is created on first start, so a fresh server package needs no manual setup.
///
/// Config: Plugins:Enabled (default true), Plugins:Dir (default "plugins", relative to the
/// content root). A dll that is native, that has no IPlugin, or that throws while loading is
/// logged and skipped - one bad mod never stops the server or the other mods.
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

        try
        {
            if (!Directory.Exists(root))
            {
                // BepInEx creates its plugin folder on first start; do the same, so "drop a dll
                // here" is true even for a server package that shipped without the directory.
                Directory.CreateDirectory(root);
                log($"[plugin] created plugin directory '{root}'");
            }
        }
        catch (Exception e)
        {
            log($"[plugin] cannot create plugin directory '{root}': {e.Message}");
            return catalog;
        }

        string[] dlls;
        try
        {
            dlls = Directory.EnumerateFiles(root, "*.dll", SearchOption.AllDirectories)
                .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception e)
        {
            log($"[plugin] cannot enumerate '{root}': {e.Message}");
            return catalog;
        }

        if (dlls.Length == 0)
        {
            log($"[plugin] no *.dll found in '{root}'; no plugins loaded");
            return catalog;
        }

        var disabledFolders = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.Ordinal);

        foreach (var dll in dlls)
        {
            // One plugin must never be able to stop the loop or the server.
            try
            {
                LoadOne(dll, root, contentRoot, services, cfg, catalog, ids, disabledFolders, log);
            }
            catch (Exception e)
            {
                log($"[plugin] '{Relative(root, dll)}' failed to load: {e}");
            }
        }

        log($"[plugin] {catalog.Plugins.Count} plugin(s) loaded from '{root}' ({dlls.Length} dll(s) scanned)");
        return catalog;
    }

    private static void LoadOne(
        string dllPath, string root, string contentRoot, IServiceCollection services, IConfiguration cfg,
        PluginCatalog catalog, HashSet<string> ids, Dictionary<string, bool> disabledFolders, Action<string> log)
    {
        var rel = Relative(root, dllPath);
        var folder = System.IO.Path.GetDirectoryName(dllPath) ?? root;

        if (IsFolderDisabled(folder, disabledFolders, log))
        {
            log($"[plugin] {rel}: its directory is disabled in plugin.json, skipped");
            return;
        }

        // The host's own contract must stay the single copy in the process (see PluginLoadContext):
        // dropping the host dll into the plugin tree is a mistake, not a mod.
        var fileName = System.IO.Path.GetFileName(dllPath);
        if (fileName.Equals("OpenLethe.PluginHost.dll", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("OpenLethe.Plugin.Abstractions.dll", StringComparison.OrdinalIgnoreCase))
        {
            log($"[plugin] {rel}: host contract assembly, skipped (keep the host's single copy)");
            return;
        }

        var pluginLog = new PluginLog(
            System.IO.Path.Combine(contentRoot, "logs", "plugins", SafeFileName(fileName) + ".log"), log);

        PluginLoadContext context;
        Assembly assembly;
        try
        {
            context = new PluginLoadContext(dllPath);
            assembly = context.LoadFromAssemblyPath(dllPath);
        }
        catch (BadImageFormatException)
        {
            // Recursive scanning necessarily walks into native libraries and satellite assemblies.
            log($"[plugin] {rel}: not a managed assembly, skipped");
            return;
        }
        catch (Exception e)
        {
            pluginLog.Write($"{rel}: assembly load failed ({e.Message}), skipped");
            return;
        }

        var types = SafeTypes(assembly, pluginLog, rel);
        var pluginTypes = types
            .Where(t => !t.IsAbstract && !t.IsInterface && !t.IsGenericTypeDefinition
                        && typeof(IPlugin).IsAssignableFrom(t))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToArray();

        if (pluginTypes.Length == 0)
        {
            pluginLog.Write($"{rel}: no IPlugin implementation, skipped");
            context.Unload();
            return;
        }

        var loadedFromThisAssembly = 0;
        foreach (var type in pluginTypes)
        {
            IPlugin plugin;
            try
            {
                plugin = (IPlugin)Activator.CreateInstance(type)!;
            }
            catch (Exception e)
            {
                pluginLog.Write($"{rel}: {type.FullName} cannot be constructed ({e.Message}), skipped");
                continue;
            }

            var id = string.IsNullOrWhiteSpace(plugin.Id) ? type.FullName ?? fileName : plugin.Id.Trim();
            if (!ids.Add(id))
            {
                pluginLog.Write($"{rel}: duplicate plugin id '{id}' ({type.FullName}), skipped");
                continue;
            }

            try
            {
                plugin.ConfigureServices(services, cfg);
            }
            catch (Exception e)
            {
                // Its services may be half-registered, so do not map its endpoints either.
                pluginLog.Write($"{id}: ConfigureServices failed, plugin disabled for this run: {e}");
                ids.Remove(id);
                continue;
            }

            catalog.Add(new LoadedPlugin(id, dllPath, plugin, context, pluginLog));
            pluginLog.Write($"{id}: loaded from '{dllPath}'");
            loadedFromThisAssembly++;
        }

        // Nothing in this assembly became a plugin: forget it instead of pinning it for the run.
        if (loadedFromThisAssembly == 0) context.Unload();
    }

    /// <summary>
    /// Type listing that survives a partially loadable assembly: dependencies a mod forgot to
    /// ship make GetTypes() throw, but the types it could load are still worth trying.
    /// </summary>
    private static Type[] SafeTypes(Assembly assembly, PluginLog log, string rel)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            var problems = e.LoaderExceptions
                .Where(x => x is not null)
                .Select(x => x!.Message)
                .Distinct()
                .Take(5);
            log.Write($"{rel}: some types could not be inspected ({string.Join(" | ", problems)})");
            return e.Types.Where(t => t is not null).ToArray()!;
        }
        catch (Exception e)
        {
            log.Write($"{rel}: type inspection failed ({e.Message}), skipped");
            return Array.Empty<Type>();
        }
    }

    /// <summary>
    /// The only key still honoured from an optional plugin.json next to the dll: "enabled": false
    /// disables every plugin in that directory, which keeps an existing install's kill switch
    /// working without making a manifest mandatory.
    /// </summary>
    private static bool IsFolderDisabled(string folder, Dictionary<string, bool> cache, Action<string> log)
    {
        if (cache.TryGetValue(folder, out var disabled)) return disabled;

        disabled = false;
        var manifest = System.IO.Path.Combine(folder, "plugin.json");
        if (File.Exists(manifest))
        {
            try
            {
                disabled = !(PluginManifest.Read(manifest)?.IsEnabled ?? true);
            }
            catch (Exception e)
            {
                log($"[plugin] {manifest}: unreadable ({e.Message}), treating the directory as enabled");
            }
        }

        cache[folder] = disabled;
        return disabled;
    }

    private static string Relative(string root, string path)
    {
        try
        {
            return System.IO.Path.GetRelativePath(root, path);
        }
        catch
        {
            return path;
        }
    }

    /// The assembly name becomes a file name; keep it inside the log directory whatever it is.
    private static string SafeFileName(string name)
    {
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        var safe = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return safe.Length == 0 ? "plugin" : safe;
    }
}
