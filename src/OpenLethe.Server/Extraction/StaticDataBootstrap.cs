using OpenLethe.Resources;

namespace OpenLethe.Server.Extraction;

/// Startup path for the game's static data. Everything comes from the local machine:
///
///   A) the addressables bundle in the Unity cache  → the newest set of tables
///   B) the game installation's Resources_moved tree → the localize files (never in A) plus
///      the handful of tables A does not carry
///
/// Nothing is fatal: a server without tables still answers /health and serves mod files, and
/// the log says exactly what is missing.
///
/// Staleness rules (a game patch must never leave stale data behind):
///   * localize / disk-only tables are re-copied when size or mtime differ — not once
///   * the bundle is re-extracted when GameAssembly.dll OR catalog.bin changed, or when the
///     bundle file itself changed, or when LIMBUS_REFRESH_STATIC=1
///   * when the cache only holds an OLD bundle (the catalog names one that was not downloaded
///     yet) the run is not marked done, so the next launch retries
public static class StaticDataBootstrap
{
    private const string MarkerName = ".static-data.json";

    // Bump when the extraction layout changes so every install re-extracts once. "folders":
    // catalog-named table folders (StaticData/static-data/<table>/<file>.json), the upstream
    // layout; older markers lack the field and hold the flat root files, which the extraction
    // then removes as stale.
    private const string CurrentLayout = "folders";

    public static void EnsureAvailable(LocalPaths paths, IStaticDataExtractor extractor, ILogger logger)
    {
        StaticData.Initialize(paths.StaticDataDir);
        logger.LogInformation("Static data: {Dir} ({Files} table file(s), {Localize} localize file(s))",
            paths.StaticDataDir, StaticData.DataFileCount, StaticData.LocalizeFileCount);

        var force = Environment.GetEnvironmentVariable("LIMBUS_REFRESH_STATIC") == "1";

        // 1. localize: content changes on every patch, so never treat an existing file as final.
        //    All three of the client's own languages are mirrored, not just English: the save
        //    editor's text language is a user choice, and reading the client's copy in place would
        //    break as soon as the game directory moves.
        var localizeCopied = 0;
        foreach (var lang in OfficialLocalizeLanguages)
        {
            localizeCopied += SyncTree(LocalizeSource(paths, lang),
                Path.Combine(paths.StaticDataDir, "Localize", lang), overwriteOnChange: true);
        }
        if (localizeCopied > 0)
        {
            StaticData.Initialize(paths.StaticDataDir);
            logger.LogInformation("Localize tables refreshed from the game installation: {Files} file(s)",
                localizeCopied);
        }

        if (StaticData.LocalizeFileCount == 0)
        {
            logger.LogWarning(
                "No localize tables under {Dir}/Localize/en; /misc/locale, identity names and skill " +
                "text will be empty. Looked for the game's copy under " +
                "LimbusCompany_Data/Assets/Resources_moved/Localize/en.",
                paths.StaticDataDir);
        }

        // 2. tables from the addressables bundle, when the game data or the cache changed
        var markerPath = Path.Combine(paths.StaticDataDir, MarkerName);
        var marker = ReadMarker(markerPath);
        var gameStamp = GameStamp(paths);
        var cacheProbe = CacheProbe();
        var needsExtract = force
                           || marker is null
                           || marker.Layout != CurrentLayout
                           || marker.GameStamp != gameStamp
                           || (cacheProbe is not null && marker.CacheProbe != cacheProbe);
        var info = StaticDataExtractInfo.None;

        if (needsExtract && extractor.IsAvailable && CanExtract(paths))
        {
            logger.LogInformation("Extracting static data from the local Unity cache into {Dir} (~10s).",
                paths.StaticDataDir);

            Directory.CreateDirectory(paths.StaticDataDir);

            // Only THIS is reported to the dashboard window, and only while it runs: the scan and
            // the copies around it happen on every launch, but this is the phase that can take a
            // minute - and while it runs, /health cannot answer yet (the server has not called
            // app.RunAsync), so the window would otherwise show one frozen "starting the server".
            // Labelling the whole method instead made every ordinary launch claim to unpack.
            StartupProgress.Stage("static-data");
            try
            {
                try
                {
                    info = extractor.Extract(paths.GameDir!, paths.StaticDataDir,
                        m => logger.LogInformation("{Message}", m));
                }
                catch (Exception e)
                {
                    logger.LogWarning("Static data extraction failed: {Message}", e.Message);
                    info = StaticDataExtractInfo.None;
                }
            }
            finally
            {
                StartupProgress.Clear();
            }

            if (info.FilesWritten > 0)
            {
                StaticData.Initialize(paths.StaticDataDir);
                if (IsBundleBehindCatalog(paths, info.BundlePath))
                {
                    // the catalog names a bundle this machine has not downloaded yet. Keep what we
                    // extracted and record the cache probe, so the next launch re-extracts only
                    // once the cache itself changed (i.e. the game fetched the newer bundle).
                    logger.LogWarning(
                        "The cached static-data bundle is older than the game's catalog (the newer " +
                        "bundle has not been downloaded yet); using the cached one and watching the " +
                        "cache for changes.");
                }

                WriteMarker(markerPath, new Marker(gameStamp, cacheProbe, info.BundlePath, Stamp(info.BundlePath), CurrentLayout));
            }
            else
            {
                logger.LogWarning("The extractor found no usable static-data bundle in the Unity cache.");
            }
        }
        else if (needsExtract && !extractor.IsAvailable)
        {
            logger.LogWarning("This build has no static-data extractor compiled in (UseUnityData=false).");
        }

        // 3. tables the bundle does not carry (or carries in an older version than the install)
        var bundleTicks = 0L;
        var bundleForTicks = info.BundlePath ?? marker?.BundlePath;
        if (bundleForTicks is not null && File.Exists(bundleForTicks))
            bundleTicks = File.GetLastWriteTimeUtc(bundleForTicks).Ticks;
        var tablesCopied = SyncTablesFromGame(paths, logger, bundleTicks);
        if (tablesCopied > 0) StaticData.Initialize(paths.StaticDataDir);

        if (StaticData.DataFileCount == 0)
        {
            Explain(logger, paths);
            return;
        }

        logger.LogInformation("Static data ready: {Files} table file(s), {Localize} localize file(s) in {Dir}",
            StaticData.DataFileCount, StaticData.LocalizeFileCount, paths.StaticDataDir);
    }

    /// <summary>
    /// Copies the game installation's tables into STATIC_DATA_DIR. Missing files are added; a
    /// file is replaced when its size differs and the installation's copy is newer than the
    /// bundle we extracted from (that is a data-only patch).
    /// </summary>
    private static int SyncTablesFromGame(LocalPaths paths, ILogger logger, long bundleTicks = 0)
    {
        var source = Path.Combine(ResourcesMovedDir(paths) ?? "", "StaticData", "static-data");
        if (!Directory.Exists(source)) return 0;

        var target = Path.Combine(paths.StaticDataDir, "StaticData", "static-data");
        Directory.CreateDirectory(target);

        // Relative path ("<table>/<file>.json", or the leaf for a top-level table) identifies a
        // table: two folders can hold the same file name (mission / event-mission), so a bare
        // file name is not unique.
        var existing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(target, "*.json", SearchOption.AllDirectories))
            existing[Path.GetRelativePath(target, file).Replace('\\', '/')] = file;

        var copied = 0;
        foreach (var file in Directory.EnumerateFiles(source, "*.json", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file).Replace('\\', '/');
            var sourceInfo = new FileInfo(file);

            if (existing.TryGetValue(relative, out var current))
            {
                // The bundle stays authoritative. Without a known bundle timestamp we never
                // overwrite: guessing would let the (older) install tree downgrade the tables
                // the extraction just produced.
                if (bundleTicks == 0) continue;

                var currentInfo = new FileInfo(current);
                if (currentInfo.Length != sourceInfo.Length && sourceInfo.LastWriteTimeUtc.Ticks > bundleTicks)
                {
                    File.Copy(file, current, overwrite: true);
                    copied++;
                    logger.LogInformation("Table replaced from the game installation: {Name}", relative);
                }

                continue;
            }

            var destination = Path.Combine(target, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: false);
            existing[relative] = destination;
            copied++;
            logger.LogInformation("Table copied from the game installation: {Name}", relative);
        }

        return copied;
    }

    /// <summary>Copies files that are missing or whose size/mtime differ. Returns files copied.</summary>
    private static int SyncTree(string? sourceDir, string targetDir, bool overwriteOnChange)
    {
        if (string.IsNullOrEmpty(sourceDir) || !Directory.Exists(sourceDir)) return 0;

        Directory.CreateDirectory(targetDir);
        var copied = 0;
        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(targetDir, Path.GetRelativePath(sourceDir, file));
            var sourceInfo = new FileInfo(file);
            var destinationInfo = new FileInfo(destination);

            var copy = !destinationInfo.Exists
                       || (overwriteOnChange &&
                           (destinationInfo.Length != sourceInfo.Length ||
                            destinationInfo.LastWriteTimeUtc != sourceInfo.LastWriteTimeUtc));

            if (!copy) continue;

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
            copied++;
        }

        return copied;
    }

    private static bool CanExtract(LocalPaths paths)
    {
        if (string.IsNullOrWhiteSpace(paths.GameDir) || !Directory.Exists(paths.GameDir)) return false;
        return true;
    }

    /// The client's own localisation languages, as it lays them out under
    /// LimbusCompany_Data/Assets/Resources_moved/Localize/&lt;lang&gt;.
    private static readonly string[] OfficialLocalizeLanguages = ["en", "jp", "kr"];

    private static string? LocalizeSource(LocalPaths paths, string lang) =>
        ResourcesMovedDir(paths) is { } moved ? Path.Combine(moved, "Localize", lang) : null;

    private static string? ResourcesMovedDir(LocalPaths paths)
    {
        if (string.IsNullOrWhiteSpace(paths.GameDir)) return null;
        var moved = Path.Combine(paths.GameDir, "LimbusCompany_Data", "Assets", "Resources_moved");
        return Directory.Exists(moved) ? moved : null;
    }

    /// <summary>
    /// Version stamp of the installation. GameAssembly.dll changes with code patches; catalog.bin
    /// changes whenever addressables content does (data-only patches).
    /// </summary>
    private static string GameStamp(LocalPaths paths)
    {
        if (string.IsNullOrWhiteSpace(paths.GameDir)) return "no-game-dir";
        var parts = new List<string>
        {
            Stamp(Path.Combine(paths.GameDir, "GameAssembly.dll")) ?? "-",
            Stamp(Path.Combine(paths.GameDir, "LimbusCompany_Data", "StreamingAssets", "aa", "catalog.bin")) ?? "-",
        };
        return string.Join('|', parts);
    }

    private static string? Stamp(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var info = new FileInfo(path);
        return info.Exists ? $"{info.Length}-{info.LastWriteTimeUtc.Ticks}" : null;
    }

    private static bool IsBundleBehindCatalog(LocalPaths paths, string? bundlePath)
    {
        if (string.IsNullOrWhiteSpace(paths.GameDir) || string.IsNullOrEmpty(bundlePath)) return false;
        var catalog = new FileInfo(Path.Combine(paths.GameDir, "LimbusCompany_Data", "StreamingAssets", "aa", "catalog.bin"));
        var bundle = new FileInfo(bundlePath);
        if (!catalog.Exists || !bundle.Exists) return false;
        return bundle.LastWriteTimeUtc < catalog.LastWriteTimeUtc;
    }

    /// <summary>
    /// Cheap fingerprint of the Unity addressables cache (file count + newest mtime of every
    /// <c>&lt;outer&gt;/&lt;inner&gt;/__data</c>). A changed probe means this machine downloaded
    /// something new, which is the only way a newer bundle can appear.
    /// </summary>
    private static string? CacheProbe()
    {
        try
        {
            var localLow = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow", "Unity");
            if (!Directory.Exists(localLow)) return null;

            var root = Directory.EnumerateDirectories(localLow)
                .FirstOrDefault(d => Path.GetFileName(d).StartsWith("ProjectMoon", StringComparison.OrdinalIgnoreCase));
            if (root is null) return null;

            var count = 0;
            var newest = 0L;
            foreach (var outer in Directory.EnumerateDirectories(root))
            foreach (var inner in Directory.EnumerateDirectories(outer))
            {
                var data = Path.Combine(inner, "__data");
                var info = new FileInfo(data);
                if (!info.Exists) continue;

                count++;
                if (info.LastWriteTimeUtc.Ticks > newest) newest = info.LastWriteTimeUtc.Ticks;
            }

            return $"{count}-{newest}";
        }
        catch
        {
            return null;
        }
    }

    private static Marker? ReadMarker(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var json = File.ReadAllText(path);
            return System.Text.Json.JsonSerializer.Deserialize<Marker>(json);
        }
        catch
        {
            return null;
        }
    }

    private static void WriteMarker(string path, Marker marker)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(marker));
        }
        catch
        {
            // a lost marker only costs one extra extraction
        }
    }

    private sealed record Marker(string GameStamp, string? CacheProbe, string? BundlePath, string? BundleStamp, string? Layout = null);

    private static void Explain(ILogger logger, LocalPaths paths)
    {
        logger.LogError(
            "No static data available.\n" +
            "  The server keeps running, but features that need the static tables (identities, " +
            "egos, mirror dungeon, story maps, localize) will be empty.\n" +
            "  Fix it by either:\n" +
            "    1) launching the game once so its Unity cache is populated, then restarting this " +
            "server with LIMBUS_GAME_DIR pointing at the game directory; or\n" +
            "    2) pointing STATIC_DATA_DIR at a directory that already contains " +
            "StaticData/static-data and Localize/en.\n" +
            "  Looked for static data in: {Dir}",
            paths.StaticDataDir);
    }
}
