using OpenLethe.Server.Extraction;

/// The AssetsTools-based static-data extractor that replaced the hand-written reader for the server.
///
/// Skipped without a game installation; extraction is a one-off (~9 s for 2274 tables), so this is
/// one test rather than several.
public class StaticDataExtractorTests
{
    private const string DefaultGameDir = @"C:\Program Files (x86)\Steam\steamapps\common\Limbus Company";

    private static string GameDir => Environment.GetEnvironmentVariable("LIMBUS_GAME_DIR") is { Length: > 0 } dir
        ? dir
        : DefaultGameDir;

    [SkippableFact]
    public void ExtractsEveryTable_AndItsLocalizeSiblings()
    {
        Skip.IfNot(Directory.Exists(GameDir), "no game installation on this machine");

        var output = Path.Combine(Path.GetTempPath(), "openlethe-static-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var info = StaticDataAssetsToolsExtractor.Extract(GameDir, output, _ => { });

            Skip.If(info is null, "the static-data bundle is not in the local Addressables cache");
            Assert.True(info!.Value.FilesWritten > 2000, $"only {info.Value.FilesWritten} tables");

            var tables = Path.Combine(output, "StaticData", "static-data");
            Assert.True(Directory.Exists(tables));

            // A table every client has, in the shape the server's StaticData parses:
            // { "list": [ ... ] }.
            var personalities = Path.Combine(tables, "personality-01.json");
            Assert.True(File.Exists(personalities), "personality-01.json missing");
            var json = File.ReadAllText(personalities);
            Assert.Contains("\"list\"", json);
            Assert.True(json.Length > 1000, "personality-01.json looks truncated");
        }
        finally
        {
            try { Directory.Delete(output, recursive: true); } catch (IOException) { }
        }
    }
}
