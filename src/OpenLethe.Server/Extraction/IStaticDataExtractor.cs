namespace OpenLethe.Server.Extraction;

/// Pulls the game's static-data tables out of the local Unity cache onto this machine.
///
/// The real implementation lives in the sibling project LimbusPrivate.UnityData and is wired
/// in at COMPILE time only when that project is present (see OpenLethe.Server.csproj,
/// UseUnityData). When it is not, NullStaticDataExtractor stands in and the server still
/// starts: it just tells the operator to provide STATIC_DATA_DIR itself.
public interface IStaticDataExtractor
{
    /// False for the null fallback: no extractor was compiled into this build.
    bool IsAvailable { get; }

    /// Extracts into outputDir and returns how many files were written (0 = nothing usable
    /// found). Must not throw for a missing game/cache: log and return 0.
    int Extract(string gameDir, string outputDir, Action<string> log);
}

/// Build without LimbusPrivate.UnityData: nothing to extract with.
public sealed class NullStaticDataExtractor : IStaticDataExtractor
{
    public bool IsAvailable => false;

    public int Extract(string gameDir, string outputDir, Action<string> log)
    {
        log("[staticdata] this build has no static-data extractor (built with UseUnityData=false)");
        return 0;
    }
}

#if UNITYDATA_EXTRACTOR
/// The real extractor: LimbusPrivate.UnityData reads the addressables catalog and the
/// static_s1_0_assets_all_* bundle from %LOCALAPPDATA%Low\Unity and writes the JSON tables.
public sealed class UnityDataStaticDataExtractor : IStaticDataExtractor
{
    public bool IsAvailable => true;

    public int Extract(string gameDir, string outputDir, Action<string> log)
    {
        var result = LimbusPrivate.UnityData.StaticDataExtractor.ExtractFromCache(gameDir, outputDir, log);
        if (result is null) return 0;
        log($"[staticdata] extracted {result.FilesWritten} file(s) from bundle {result.BundlePath} " +
            $"(sha256 {result.BundleSha256}) into {result.OutputDir}");
        return result.FilesWritten;
    }
}
#endif

public static class StaticDataExtractors
{
    /// The extractor this build was compiled with.
    public static IStaticDataExtractor Create() =>
#if UNITYDATA_EXTRACTOR
        new UnityDataStaticDataExtractor();
#else
        new NullStaticDataExtractor();
#endif
}
