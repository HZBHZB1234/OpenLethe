using System.Reflection;
using System.Runtime.Loader;

namespace OpenLethe.Plugins;

/// One collectible load context per plugin, so a broken or unloaded plugin takes its assembly
/// (and its dependencies) with it instead of lingering in the default context forever.
/// Dependencies resolve against the plugin's own directory via AssemblyDependencyResolver.
internal sealed class PluginLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;

    public PluginLoadContext(string mainAssemblyPath)
        : base("OpenLethe.Plugin:" + Path.GetFileNameWithoutExtension(mainAssemblyPath), isCollectible: true)
    {
        _resolver = new AssemblyDependencyResolver(mainAssemblyPath);
    }

    protected override Assembly? Load(AssemblyName name)
    {
        // The host's own contract must stay the single copy in the process: returning null
        // hands resolution to the default context, where IPlugin lives. A plugin that ships
        // its own OpenLethe.PluginHost.dll would otherwise get a second, incompatible IPlugin.
        if (name.Name is "OpenLethe.PluginHost" or "OpenLethe.Plugin.Abstractions") return null;

        var path = _resolver.ResolveAssemblyToPath(name);
        return path is null ? null : LoadFromAssemblyPath(path);
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return path is null ? IntPtr.Zero : LoadUnmanagedDllFromPath(path);
    }
}
