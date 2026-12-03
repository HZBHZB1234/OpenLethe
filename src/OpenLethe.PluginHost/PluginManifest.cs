using System.Text.Json;

namespace OpenLethe.Plugins;

/// plugins/&lt;id&gt;/plugin.json — { "id", "version", "entry", "enabled" }. Unknown keys are
/// ignored so a plugin can carry its own metadata; a missing "enabled" means enabled.
public sealed class PluginManifest
{
    public string Id { get; set; } = "";
    public string Version { get; set; } = "";
    /// Assembly file name (or path relative to the plugin directory) holding the IPlugin.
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
