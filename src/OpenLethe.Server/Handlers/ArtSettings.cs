using System.Text.Json;

namespace OpenLethe.Server.Handlers;

/// <summary>
/// Where the save editor's artwork comes from. A player may prefer the mirror (no decode cost) or
/// the local game data (works offline, and is the original image rather than the mirror's quantised
/// copy), so this is a setting rather than a hard-coded choice.
///
/// Values:
///   auto   - local decode first, mirror when this machine has no cached bundle for the id (default)
///   local  - local only; an id the cache cannot serve shows the text plate
///   mirror - the third-party host only (the behaviour before local decoding existed)
///   off    - no pictures at all, text plates only
///
/// Stored next to the save database so it survives a package upgrade; the ART_SOURCE environment
/// variable wins over it, which is how a headless test or a locked-down install pins a value.
/// </summary>
public static class ArtSettings
{
    public const string Auto = "auto";
    public const string Local = "local";
    public const string Mirror = "mirror";
    public const string Off = "off";

    private static readonly string[] Valid = [Auto, Local, Mirror, Off];

    private static readonly object Gate = new();

    public static bool IsValid(string? value) =>
        value is not null && Valid.Contains(value, StringComparer.OrdinalIgnoreCase);

    /// The configured source, or <see cref="Auto"/> when nothing usable is configured.
    public static string Load(LocalPaths paths)
    {
        var pinned = Environment.GetEnvironmentVariable("ART_SOURCE");
        if (IsValid(pinned)) return pinned!.Trim().ToLowerInvariant();

        lock (Gate)
        {
            try
            {
                var file = SettingsPath(paths);
                if (!File.Exists(file)) return Auto;

                using var stream = File.OpenRead(file);
                using var doc = JsonDocument.Parse(stream);
                if (doc.RootElement.TryGetProperty("artSource", out var value) && value.ValueKind == JsonValueKind.String)
                {
                    var configured = value.GetString();
                    if (IsValid(configured)) return configured!.Trim().ToLowerInvariant();
                }
            }
            catch (JsonException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            return Auto;
        }
    }

    /// Persists the source. Returns the value actually stored (validated).
    public static string Save(LocalPaths paths, string? value)
    {
        var normalized = IsValid(value) ? value!.Trim().ToLowerInvariant() : Auto;

        lock (Gate)
        {
            var file = SettingsPath(paths);
            var directory = Path.GetDirectoryName(file);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            // Write-then-rename: a dashboard read must never see half a settings file.
            var temp = file + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new { artSource = normalized }));
            File.Move(temp, file, overwrite: true);
        }

        return normalized;
    }

    /// True when the environment pinned the value, so the panel can say the choice is locked.
    public static bool IsPinned() => IsValid(Environment.GetEnvironmentVariable("ART_SOURCE"));

    private static string SettingsPath(LocalPaths paths)
    {
        var dataDir = Path.GetDirectoryName(paths.DbPath);
        var root = string.IsNullOrEmpty(dataDir) ? paths.ContentRoot : dataDir;
        return Path.Combine(root, "settings.json");
    }
}
