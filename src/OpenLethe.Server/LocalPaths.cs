namespace OpenLethe.Server;

/// Everything the server reads from the LOCAL MACHINE, resolved once at startup.
///
/// The server ships no data of its own: the game's tables, the mod files the launcher
/// downloads and the save database all live on the player's disk. Each directory is
/// overridable in this order: explicit environment variable, configuration key, default
/// under the content root. Every env var is optional - a bare `dotnet run` starts.
public sealed class LocalPaths
{
    /// The server's working directory (the unzipped server folder in a real install).
    public required string ContentRoot { get; init; }

    /// SQLite file. Default &lt;content root&gt;/data/openlethe.db; the directory is created.
    public required string DbPath { get; init; }

    /// Static-data root. Default &lt;content root&gt;/static. Layout:
    /// &lt;dir&gt;/StaticData/static-data/*.json and &lt;dir&gt;/Localize/en/*.json.
    public required string StaticDataDir { get; init; }

    /// Where the launcher's files (Lethe.dll, ...) are served from. The framework points this
    /// at the game's BepInEx/plugins, so one copy serves both the mod loader and the launcher.
    public required string ModFilesDir { get; init; }

    /// The game installation, used only to find the Unity cache for static-data extraction.
    /// Empty when unknown: the server then logs that it cannot extract and keeps starting.
    public required string GameDir { get; init; }

    /// Where <see cref="StartupProgress"/> reports what the server is doing before /health can
    /// answer: &lt;PORTABLELETHE_ROOT&gt;\state\server-startup.txt. Null when the framework did
    /// not start this process (a bare `dotnet run`), because then there is no window to tell.
    public string? StartupProgressPath { get; init; }

    /// <summary>
    /// The launcher's own folder (PORTABLELETHE_ROOT, which the framework exports before starting
    /// us). It is NOT the content root: a real install is flat, so the server runs from
    /// &lt;game&gt;\PortableLethe\server\ while launcher.json and state\ live one level up. Null
    /// when this process was started by hand.
    /// </summary>
    public string? FrameworkRoot { get; init; }

    public static LocalPaths Resolve(IConfiguration cfg, IHostEnvironment env)
    {
        var root = env.ContentRootPath;

        // Configuration only: an environment variable named DbPath already wins through the
        // standard configuration chain, and keeping it out of LocalPaths means a test host's
        // UseSetting("DbPath", ...) is not silently overridden by a machine-wide variable.
        var dbPath = cfg["DbPath"];
        if (string.IsNullOrWhiteSpace(dbPath)) dbPath = Path.Combine("data", "openlethe.db");

        var gameDir = Env("LIMBUS_GAME_DIR") ?? cfg["GameDir"];

        // The framework exports its own root before starting us; state\ is where it watches for
        // progress (see StartupProgress). Absent = standalone run, no reporter.
        var frameworkRoot = Env("PORTABLELETHE_ROOT");

        return new LocalPaths
        {
            ContentRoot = root,
            DbPath = Absolute(dbPath, root),
            StaticDataDir = Dir(cfg, root, "STATIC_DATA_DIR", "StaticDataDir", "static"),
            ModFilesDir = Dir(cfg, root, "MOD_FILES_DIR", "ModFilesDir", "modfiles"),
            GameDir = string.IsNullOrWhiteSpace(gameDir) ? "" : Absolute(gameDir, root),
            FrameworkRoot = string.IsNullOrWhiteSpace(frameworkRoot) ? null : Absolute(frameworkRoot, root),
            StartupProgressPath = string.IsNullOrWhiteSpace(frameworkRoot)
                ? null
                : Path.Combine(Absolute(frameworkRoot, root), "state", "server-startup.txt"),
        };
    }

    private static string Dir(IConfiguration cfg, string root, string envVar, string key, string fallback) =>
        Absolute(Env(envVar) ?? cfg[key] ?? fallback, root);

    private static string Absolute(string path, string root)
    {
        path = Environment.ExpandEnvironmentVariables(path.Trim());
        return Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(root, path));
    }

    private static string? Env(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}
