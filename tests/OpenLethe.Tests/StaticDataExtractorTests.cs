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
            // { "list": [ ... ] }, under the table folder the catalog names for it.
            var personalities = Path.Combine(tables, "personality", "personality-01.json");
            Assert.True(File.Exists(personalities), "personality/personality-01.json missing");
            var json = File.ReadAllText(personalities);
            Assert.Contains("\"list\"", json);
            Assert.True(json.Length > 1000, "personality-01.json looks truncated");

            // The tables a flat layout lost (their file names do not start with their table name,
            // so the server's flat prefix grouping could not see them): battle-mirrordungeon
            // (boss/extreme/hidden rewards), abnormality-event (MD choice events), battle-ab.
            var battle = Path.Combine(tables, "battle-mirrordungeon");
            Assert.True(Directory.Exists(battle), "battle-mirrordungeon/ folder missing");
            Assert.True(Directory.GetFiles(battle, "*.json").Length >= 24,
                $"battle-mirrordungeon has only {Directory.GetFiles(battle, "*.json").Length} files");
            Assert.True(File.Exists(Path.Combine(battle, "mirrordungeon-abbattle6-extreme.json")));
            Assert.True(File.Exists(Path.Combine(battle, "mirrordungeon-abbattle7-hidden.json")));

            var events = Path.Combine(tables, "abnormality-event");
            Assert.True(Directory.Exists(events), "abnormality-event/ folder missing");
            Assert.True(Directory.GetFiles(events, "*.json").Length >= 47,
                $"abnormality-event has only {Directory.GetFiles(events, "*.json").Length} files");
            Assert.True(File.Exists(Path.Combine(events, "mirror-dungeon-action-choice-event.json")));

            var battleAb = Path.Combine(tables, "battle-ab");
            Assert.True(Directory.Exists(battleAb), "battle-ab/ folder missing");
            Assert.True(Directory.GetFiles(battleAb, "*.json").Length >= 20,
                $"battle-ab has only {Directory.GetFiles(battleAb, "*.json").Length} files");

            // A top-level table stays at the static-data root (its catalog folder is "").
            Assert.True(File.Exists(Path.Combine(tables, "static-data-info.json")));

            // A leaf name used by two folders (mission / event-mission) is written to both.
            Assert.True(File.Exists(Path.Combine(tables, "mission", "event-walpu10-mission.json")));
            Assert.True(File.Exists(Path.Combine(tables, "event-mission", "event-walpu10-mission.json")));
        }
        finally
        {
            try { Directory.Delete(output, recursive: true); } catch (IOException) { }
        }
    }
}
