using OpenLethe.Resources;

namespace OpenLethe.Server.Extraction;

/// Startup path for the game's static data: point the reader at the local directory and, when
/// it is missing or empty, try to extract the tables from the player's Unity cache.
///
/// Nothing here is fatal. A server with no static data can still answer /health (the framework
/// polls it) and serve mod files; the game handlers will behave as if the season had no tables,
/// and the log says exactly what to do about it.
public static class StaticDataBootstrap
{
    public static void EnsureAvailable(
        LocalPaths paths, IStaticDataExtractor extractor, ILogger logger)
    {
        StaticData.Initialize(paths.StaticDataDir);
        logger.LogInformation("Static data: {Dir} ({Files} table file(s), {Localize} localize file(s))",
            paths.StaticDataDir, StaticData.DataFileCount, StaticData.LocalizeFileCount);

        // The game ships exactly the trees the upstream repo keeps as fixtures:
        //   LimbusCompany_Data/Assets/Resources_moved/Localize/en/*.json
        //   LimbusCompany_Data/Assets/Resources_moved/StaticData/static-data/<table>/<file>.json
        // so none of it has to be shipped with the server. Localize is not in the addressables
        // static bundle, so the installation is its only local source.
        var localize = OverlayLocalizeFromGame(paths, logger);

        if (StaticData.LocalizeFileCount == 0 && localize == 0)
        {
            logger.LogWarning(
                "No localize tables under {Dir}/Localize/en; /misc/locale, identity names and " +
                "skill text will be empty until the game files are found (looked under " +
                "LimbusCompany_Data/Assets/Resources_moved/Localize/en).",
                paths.StaticDataDir);
        }

        var markerPath = Path.Combine(paths.StaticDataDir, ".extracted-from-cache");
        var stamp = GameStamp(paths);
        var needsExtract = stamp is not null && ReadMarker(markerPath) != stamp;

        if (!needsExtract && StaticData.DataFileCount > 0)
        {
            OverlayMissingTablesFromGame(paths, logger);
            Report(logger, paths);
            return;
        }

        if (!extractor.IsAvailable)
        {
            Explain(logger, paths, "this build has no static-data extractor compiled in");
            OverlayMissingTablesFromGame(paths, logger);
            Report(logger, paths);
            return;
        }

        if (string.IsNullOrWhiteSpace(paths.GameDir))
        {
            Explain(logger, paths, "the game directory is unknown (set LIMBUS_GAME_DIR or GameDir)");
            return;
        }

        if (!Directory.Exists(paths.GameDir))
        {
            Explain(logger, paths, $"the game directory '{paths.GameDir}' does not exist");
            return;
        }

        logger.LogWarning(
            "Extracting static data from the local Unity cache into {Dir} (this can take ~10s).",
            paths.StaticDataDir);

        int written;
        try
        {
            Directory.CreateDirectory(paths.StaticDataDir);
            written = extractor.Extract(paths.GameDir, paths.StaticDataDir, m => logger.LogInformation("{Message}", m));
        }
        catch (Exception e)
        {
            Explain(logger, paths, $"extraction failed: {e.Message}");
            return;
        }

        StaticData.Initialize(paths.StaticDataDir);
        if (written > 0 && StaticData.DataFileCount > 0)
        {
            if (stamp is not null) WriteMarker(markerPath, stamp);
            OverlayMissingTablesFromGame(paths, logger);
            Report(logger, paths);
            return;
        }

        Explain(logger, paths, "the extractor found no static-data bundle in the Unity cache");
    }

    private static void Report(ILogger logger, LocalPaths paths)
    {
        logger.LogInformation("Static data ready: {Files} table file(s), {Localize} localize file(s) in {Dir}",
            StaticData.DataFileCount, StaticData.LocalizeFileCount, paths.StaticDataDir);
    }

    /// <summary>
    /// Cheap version stamp of the installation: GameAssembly.dll changes on every game update,
    /// which is exactly when the cached tables can be stale.
    /// </summary>
    private static string? GameStamp(LocalPaths paths)
    {
        if (string.IsNullOrWhiteSpace(paths.GameDir)) return null;
        var assembly = Path.Combine(paths.GameDir, "GameAssembly.dll");
        if (!File.Exists(assembly)) return null;

        var info = new FileInfo(assembly);
        return $"{info.Length}-{info.LastWriteTimeUtc.Ticks}";
    }

    private static string? ReadMarker(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path).Trim() : null; }
        catch { return null; }
    }

    private static void WriteMarker(string path, string stamp)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, stamp);
        }
        catch { /* a failed marker only costs one extra extraction */ }
    }

    /// <summary>
    /// Copies <c>Localize/en/*.json</c> out of the game installation
    /// (<c>LimbusCompany_Data/Assets/Resources_moved/Localize/en</c>) into STATIC_DATA_DIR.
    /// These files are not in the addressables static bundle, so this is the only local source.
    /// Returns the number of files copied.
    /// </summary>
    private static int OverlayLocalizeFromGame(LocalPaths paths, ILogger logger)
    {
        var moved = ResourcesMovedDir(paths);
        if (moved is null) return 0;

        var source = Path.Combine(moved, "Localize", "en");
        if (!Directory.Exists(source)) return 0;

        var target = Path.Combine(paths.StaticDataDir, "Localize", "en");
        var copied = CopyMissing(source, target, overwrite: false);
        if (copied > 0)
        {
            StaticData.Initialize(paths.StaticDataDir);
            logger.LogInformation("Localize tables copied from the game installation: {Files} file(s)", copied);
        }

        return copied;
    }

    /// <summary>
    /// Fills in tables the addressables bundle does not carry (the disk tree is the base game
    /// set). Existing files always win: the bundle contents are newer. Returns files copied.
    /// </summary>
    private static int OverlayMissingTablesFromGame(LocalPaths paths, ILogger logger)
    {
        var moved = ResourcesMovedDir(paths);
        if (moved is null) return 0;

        var source = Path.Combine(moved, "StaticData", "static-data");
        if (!Directory.Exists(source)) return 0;

        var target = Path.Combine(paths.StaticDataDir, "StaticData", "static-data");
        Directory.CreateDirectory(target);

        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var existing in Directory.EnumerateFiles(target, "*.json", SearchOption.AllDirectories))
            known.Add(Path.GetFileNameWithoutExtension(existing));
        foreach (var flat in Directory.EnumerateFiles(paths.StaticDataDir, "*.json", SearchOption.TopDirectoryOnly))
            known.Add(Path.GetFileNameWithoutExtension(flat));

        var copied = 0;
        foreach (var file in Directory.EnumerateFiles(source, "*.json", SearchOption.AllDirectories))
        {
            if (!known.Add(Path.GetFileNameWithoutExtension(file))) continue;

            var relative = Path.GetRelativePath(source, file);
            var destination = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: false);
            copied++;
        }

        if (copied > 0)
        {
            StaticData.Initialize(paths.StaticDataDir);
            logger.LogInformation("Static tables only present in the game installation: {Files} file(s)", copied);
        }

        return copied;
    }

    private static string? ResourcesMovedDir(LocalPaths paths)
    {
        if (string.IsNullOrWhiteSpace(paths.GameDir)) return null;
        var moved = Path.Combine(paths.GameDir, "LimbusCompany_Data", "Assets", "Resources_moved");
        return Directory.Exists(moved) ? moved : null;
    }

    private static int CopyMissing(string sourceDir, string targetDir, bool overwrite)
    {
        Directory.CreateDirectory(targetDir);
        var copied = 0;
        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceDir, file);
            var destination = Path.Combine(targetDir, relative);
            if (!overwrite && File.Exists(destination)) continue;

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite);
            copied++;
        }

        return copied;
    }

    /// The actionable half of a failure: what is missing, and the two ways to fix it.
    private static void Explain(ILogger logger, LocalPaths paths, string reason)
    {
        logger.LogError(
            "No static data available ({Reason}).\n" +
            "  The server will keep running, but game features that need the static tables " +
            "(identities, egos, mirror dungeon, story maps, localize) will be empty.\n" +
            "  Fix it by either:\n" +
            "    1) launching the game once so its Unity cache is populated, then restarting this " +
            "server with LIMBUS_GAME_DIR pointing at the game directory; or\n" +
            "    2) pointing STATIC_DATA_DIR at a directory that already contains " +
            "StaticData/static-data and Localize/en.\n" +
            "  Looked for static data in: {Dir}",
            reason, paths.StaticDataDir);
    }
}
