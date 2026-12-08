namespace OpenLethe.Server.Extraction;

/// What one extraction run actually did. <see cref="BundlePath"/> is the addressables bundle
/// the tables came from, which lets the caller judge whether that source is current.
public readonly record struct StaticDataExtractInfo(int FilesWritten, string? BundlePath, string? BundleSha256)
{
    public static readonly StaticDataExtractInfo None = new(0, null, null);
}

/// Pulls the game's static-data tables out of the local Unity cache onto this machine.
///
/// The real implementation lives in the sibling project PortableLethe.UnityData and is wired
/// in at COMPILE time only when that project is present (see OpenLethe.Server.csproj,
/// UseUnityData). When it is not, NullStaticDataExtractor stands in and the server still
/// starts: it just tells the operator to provide STATIC_DATA_DIR itself.
public interface IStaticDataExtractor
{
    /// False for the null fallback: no extractor was compiled into this build.
    bool IsAvailable { get; }

    /// Extracts into outputDir. Must not throw for a missing game/cache: log and return
    /// <see cref="StaticDataExtractInfo.None"/>.
    StaticDataExtractInfo Extract(string gameDir, string outputDir, Action<string> log);
}

/// Build without PortableLethe.UnityData: nothing to extract with.
public sealed class NullStaticDataExtractor : IStaticDataExtractor
{
    public bool IsAvailable => false;

    public StaticDataExtractInfo Extract(string gameDir, string outputDir, Action<string> log)
    {
        log("[staticdata] this build has no static-data extractor (built with UseUnityData=false)");
        return StaticDataExtractInfo.None;
    }
}

#if UNITYDATA_EXTRACTOR
/// The real extractor: PortableLethe.UnityData reads the addressables catalog and the
/// static_s1_0_assets_all_* bundle from %LOCALAPPDATA%Low\Unity and writes the JSON tables.
public sealed class UnityDataStaticDataExtractor : IStaticDataExtractor
{
    public bool IsAvailable => true;

    public StaticDataExtractInfo Extract(string gameDir, string outputDir, Action<string> log)
    {
        var result = PortableLethe.UnityData.StaticDataExtractor.ExtractFromCache(gameDir, outputDir, log);
        if (result is null) return StaticDataExtractInfo.None;

        log($"[staticdata] extracted {result.FilesWritten} file(s) from bundle {result.BundlePath} " +
            $"(sha256 {result.BundleSha256}) into {result.OutputDir}");
        return new StaticDataExtractInfo(result.FilesWritten, result.BundlePath, result.BundleSha256);
    }
}
#endif

/// Extracts the static-data bundle with AssetsTools.NET, then falls back to the hand-written
/// PortableLethe.UnityData reader. The library path runs first because it follows Unity's typetrees
/// (no code change when a layout moves) and knows which tables are current; the hand-written reader
/// stays as the fallback for a build without the package.
public sealed class AssetsToolsFirstStaticDataExtractor : IStaticDataExtractor
{
    public bool IsAvailable => true;

    public StaticDataExtractInfo Extract(string gameDir, string outputDir, Action<string> log)
    {
        var viaLibrary = StaticDataAssetsToolsExtractor.Extract(gameDir, outputDir, log);
        if (viaLibrary is { FilesWritten: > 0 }) return viaLibrary.Value;

        log("[staticdata] AssetsTools produced nothing; falling back to the hand-written reader");
#if UNITYDATA_EXTRACTOR
        return new UnityDataStaticDataExtractor().Extract(gameDir, outputDir, log);
#else
        return StaticDataExtractInfo.None;
#endif
    }
}

public static class StaticDataExtractors
{
    /// The extractor this build was compiled with.
    public static IStaticDataExtractor Create() => new AssetsToolsFirstStaticDataExtractor();
}

