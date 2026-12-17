using System.Security.Cryptography;
using System.Text;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using PortableLethe.UnityData;

namespace OpenLethe.Server.Extraction;

/// Pulls the game's static-data tables out of the local Unity cache with AssetsTools.NET.
///
/// This replaces the hand-written reader (UnityFS container + SerializedFile object table + a raw
/// TextAsset field walk) for the server. The hand-written path is kept in PortableLethe.UnityData as
/// the fallback and for the launcher, but there is no reason for the server to parse Unity's binary
/// formats itself when it already ships a maintained library: the typetree does the field walking,
/// so a Unity layout change does not need a code change here.
///
/// Measured against the hand-written extractor on the same bundle: 2273 of 2273 tables present, 2272
/// byte-identical, and the one difference is a table the old flow had left stale (it only ever adds
/// files). This one also removes tables the bundle no longer has.
public static class StaticDataAssetsToolsExtractor
{
    public const string StaticBundleFragment = "static_s1_0_assets_all_";

    private const string StaticDataRelativeDir = "StaticData/static-data";
    private const string LocalizeRelativeDir = "Localize/en";
    private const string LocalizePrefix = "EN_";

    /// <summary>
    /// Extracts every TextAsset of the cached static-data bundle into
    /// <c>&lt;outputDir&gt;/StaticData/static-data</c> (file name = asset name + ".json") and the
    /// <c>EN_*</c> ones into <c>&lt;outputDir&gt;/Localize/en</c>. Null when nothing could be read.
    /// </summary>
    public static StaticDataExtractInfo? Extract(string gameDir, string outputDir, Action<string> log)
    {
        log ??= _ => { };
        if (string.IsNullOrWhiteSpace(outputDir)) throw new ArgumentException("outputDir is required", nameof(outputDir));

        var bundles = UnityContentLocator.ResolveCachedByFragment(gameDir, StaticBundleFragment, log);
        if (bundles.Count == 0)
        {
            log("[staticdata] the static-data bundle is not in the local Unity cache");
            return null;
        }

        // The bundle's TextAssets only carry a file name. The Addressables catalog remembers the
        // original asset path (StaticData/static-data/<table>/<file>.json), which is how the
        // extracted tree is laid out in the upstream folder form the server's folder lookups
        // expect. Without a catalog the files land flat and those lookups cannot see them.
        var folders = StaticDataFolders.TryLoad(gameDir, log);
        if (folders is null)
            log("[staticdata] no catalog folder map available; tables will be written flat");
        else
            log($"[staticdata] catalog folder map: {folders.Count} table file name(s)");

        foreach (var bundle in bundles)
        {
            try
            {
                var result = ExtractFromBundle(bundle.CachePath, outputDir, log, folders);
                if (result.FilesWritten > 0) return result;
            }
            catch (Exception ex)
            {
                log($"[staticdata] '{bundle.CachePath}' failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        return null;
    }

    /// <summary>Extracts from one explicit bundle file.</summary>
    /// <param name="foldersByStem">
    /// Catalog-derived table folder per TextAsset file name (static-data relative, e.g.
    /// "battle-mirrordungeon"). When null or a name is absent the table is written flat at the
    /// static-data root.
    /// </param>
    public static StaticDataExtractInfo ExtractFromBundle(string bundlePath, string outputDir, Action<string> log,
        IReadOnlyDictionary<string, List<string>>? foldersByStem = null)
    {
        log ??= _ => { };
        var fullBundle = Path.GetFullPath(bundlePath);
        if (!File.Exists(fullBundle)) throw new FileNotFoundException($"bundle not found: '{fullBundle}'", fullBundle);

        string sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fullBundle))).ToLowerInvariant();
        log($"[staticdata] bundle '{fullBundle}' ({new FileInfo(fullBundle).Length} bytes, sha256 {sha256})");

        var staticDir = Path.Combine(Path.GetFullPath(outputDir), StaticDataRelativeDir);
        var localizeDir = Path.Combine(Path.GetFullPath(outputDir), LocalizeRelativeDir);
        Directory.CreateDirectory(staticDir);

        var manager = new AssetsManager();
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int files = 0;
        int localize = 0;
        long bytes = 0;

        try
        {
            var bundle = manager.LoadBundleFile(fullBundle, unpackIfPacked: false);
            int fileCount = bundle.file.BlockAndDirInfo.DirectoryInfos.Count;

            for (int index = 0; index < fileCount; index++)
            {
                AssetsFileInstance instance;
                try
                {
                    instance = manager.LoadAssetsFileFromBundle(bundle, index, loadDeps: false);
                }
                catch (Exception)
                {
                    continue; // .resS and friends are not assets files
                }

                foreach (var info in instance.file.GetAssetsOfType((int)AssetClassID.TextAsset))
                {
                    var baseField = manager.GetBaseField(instance, info);
                    var nameField = baseField["m_Name"];
                    var scriptField = baseField["m_Script"];
                    if (nameField.IsDummy || scriptField.IsDummy) continue;

                    string name = nameField.AsString;
                    string text = scriptField.AsString;
                    if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(text)) continue;

                    bool isLocalize = name.StartsWith(LocalizePrefix, StringComparison.OrdinalIgnoreCase);
                    if (isLocalize) Directory.CreateDirectory(localizeDir);

                    var targets = new List<string>();
                    if (!isLocalize && foldersByStem is not null
                        && foldersByStem.TryGetValue(name, out var folders) && folders.Count > 0)
                    {
                        foreach (var folder in folders)
                        {
                            var dir = StaticDataFolders.TargetDirectory(staticDir, folder);
                            if (dir is null)
                            {
                                log($"[staticdata] TextAsset '{name}': unsafe catalog folder '{folder}' skipped");
                                continue;
                            }
                            Directory.CreateDirectory(dir);
                            targets.Add(Path.Combine(dir, Sanitize(name) + ".json"));
                        }
                    }
                    if (targets.Count == 0)
                        targets.Add(Path.Combine(isLocalize ? localizeDir : staticDir, Sanitize(name) + ".json"));

                    foreach (var target in targets)
                    {
                        if (written.Contains(target)) continue;
                        // Write-then-rename: an interrupted run must not leave a truncated table behind.
                        var temp = target + ".tmp";
                        File.WriteAllText(temp, text, new UTF8Encoding(false));
                        File.Move(temp, target, overwrite: true);

                        written.Add(target);
                        files++;
                        if (isLocalize) localize++;
                        bytes += Encoding.UTF8.GetByteCount(text);
                    }
                }
            }
        }
        finally
        {
            manager.UnloadAll(unloadClassData: true);
        }

        // The bundle is authoritative: a table it no longer carries is gone, not "kept from last
        // patch". (The bootstrap re-adds install-side tables afterwards.) Recursive on purpose:
        // a layout change (flat -> foldered) leaves the previous layout's files at the root, and
        // a table moved to another folder must not survive in both places.
        var removed = 0;
        foreach (var existing in Directory.EnumerateFiles(staticDir, "*.json", SearchOption.AllDirectories))
        {
            if (written.Contains(existing)) continue;
            try
            {
                File.Delete(existing);
                removed++;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        foreach (var dir in Directory.EnumerateDirectories(staticDir, "*", SearchOption.AllDirectories)
                     .OrderByDescending(d => d.Length))
        {
            try { if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        log($"[staticdata] wrote {files} table(s) ({localize} localize), {bytes} bytes, removed {removed} stale -> '{staticDir}'");

        return new StaticDataExtractInfo(files, fullBundle, sha256);
    }

    private static string Sanitize(string name)
    {
        foreach (char invalid in Path.GetInvalidFileNameChars()) name = name.Replace(invalid, '_');
        name = name.Trim().TrimEnd('.');
        return name.Length > 180 ? name[..180] : name;
    }
}
