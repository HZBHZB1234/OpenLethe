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

        if (StaticData.LocalizeFileCount == 0)
        {
            logger.LogWarning(
                "No localize tables under {Dir}/Localize/en; /misc/locale, identity names and " +
                "skill text will be empty until the game's lang files are extracted there.",
                paths.StaticDataDir);
        }

        if (StaticData.DataFileCount > 0) return;

        logger.LogWarning(
            "Static data is missing or empty at {Dir}; trying to extract it from the local Unity cache.",
            paths.StaticDataDir);

        if (!extractor.IsAvailable)
        {
            Explain(logger, paths, "this build has no static-data extractor compiled in");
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
            logger.LogInformation("Static data extracted: {Files} table file(s) in {Dir}",
                StaticData.DataFileCount, paths.StaticDataDir);
            return;
        }

        Explain(logger, paths, "the extractor found no static-data bundle in the Unity cache");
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
