using System.Text.Json;

namespace OpenLethe.Plugins;

/// plugins/&lt;任何目录&gt;/plugin.json — an OPTIONAL file. Since the loader scans every *.dll
/// recursively, a manifest is no longer needed to install a plugin; the only key still read is
/// "enabled": false, which disables every plugin in that directory (an existing install's kill
/// switch keeps working). Unknown keys are ignored so a plugin can carry its own metadata.
public sealed class PluginManifest
{
    public string Id { get; set; } = "";
    public string Version { get; set; } = "";
    /// Unused by the loader (the assembly is found by scanning its directory); kept so old
    /// manifests still deserialize.
    public string Entry { get; set; } = "";
    public bool? Enabled { get; set; }

    public bool IsEnabled => Enabled ?? true;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static PluginManifest? Read(string path)
    {
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<PluginManifest>(stream, Options);
    }
}
