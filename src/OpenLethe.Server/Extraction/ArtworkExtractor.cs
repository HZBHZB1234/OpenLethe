using AssetsTools.NET;
using AssetsTools.NET.Extra;
using AssetsTools.NET.Texture;
using System.Buffers.Binary;
using System.Globalization;
using PortableLethe.UnityData;

namespace OpenLethe.Server.Extraction;

/// One exported picture and where it came from.
public sealed record ArtworkResult(byte[] Png, int Width, int Height, string TextureName, string BundlePath);

/// Turns the game's own sprite bundles into PNG bytes for the save editor.
///
/// The panel used to borrow its artwork from a third-party mirror. Everything it shows is already on
/// the player's disk: the Addressables cache holds the sprite bundles, and each picture is a
/// Texture2D whose name is the addressables key minus ".png" (Unit_Info/10101_normal_info.png ->
/// texture "10101_normal_info"). This class opens that bundle with AssetsTools.NET, decodes the
/// texture and re-encodes it as PNG - no network, no bundled art, no modification of game files.
///
/// Quality note: the mirror serves a 256-colour quantised copy of the same image (measured PSNR
/// ~41 dB against the original); this path decodes the original DXT-compressed texture.
public static class ArtworkExtractor
{
    /// Which picture to draw for an identity or an E.G.O, in order of preference.
    ///
    /// The variants are the client's own: identities have `_normal_` and `_gacksung_` art, E.G.O
    /// have `_cg` plus the eroded `_e_cg`. `Unit_Info` is the card-shaped picture the mirror also
    /// serves; `Unit_Profile` / `Unit_Portrait` / `Unit_CG` are the fallbacks for the ids that only
    /// have those.
    public static IReadOnlyList<string> CandidateKeys(string kind, long id, string? variant)
    {
        var suffix = NormalizeVariant(variant);
        var keys = new List<string>(4);

        switch (kind.ToLowerInvariant())
        {
            case "egos":
                keys.Add($"Unit_EgoCG/{id}_cg.png");
                keys.Add($"Unit_EgoCG/{id}_e_cg.png");
                break;

            default: // "identities"
                keys.Add($"Unit_Info/{id}_{suffix}_info.png");
                keys.Add($"Unit_Profile/{id}_{suffix}_profile.png");
                keys.Add($"Unit_Portrait/{id}_portrait.png");
                keys.Add($"Unit_CG/{id}_{suffix}.png");
                break;
        }

        return keys;
    }

    /// The texture name a key points at: "Unit_Info/10101_normal_info.png" -> "10101_normal_info".
    public static string TextureNameFor(string key)
    {
        var slash = key.LastIndexOf('/');
        var leaf = slash >= 0 ? key[(slash + 1)..] : key;
        return leaf.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? leaf[..^4] : leaf;
    }

    /// <summary>
    /// The picture for one id: a mod's own PNG first, then the game's bundles.
    ///
    /// The order is not negotiable. A custom identity's id is invented by the mod author, so it is in
    /// no addressables catalog and no bundle: the only picture that exists is the PNG the mod ships
    /// in custom_sprites (see <see cref="ModContent"/>). For every shipped id there is no such file
    /// and this costs one failed dictionary lookup.
    /// </summary>
    public static ArtworkResult? Extract(LocalPaths paths, string kind, long id, string? variant,
        Action<string>? log = null)
    {
        if (id <= 0) return null;

        var sprite = ModContent.Sprite(paths, kind, id);
        if (ModContent.IsServablePng(sprite, out var size))
        {
            try
            {
                var png = File.ReadAllBytes(sprite!);
                var (width, height) = PngSize(png);
                log?.Invoke($"[art] '{kind}/{id}' <- {sprite} ({width}x{height}, {size} bytes, from a mod)");
                return new ArtworkResult(png, width, height,
                    Path.GetFileNameWithoutExtension(sprite!) ?? id.ToString(CultureInfo.InvariantCulture), sprite!);
            }
            catch (IOException ex)
            {
                log?.Invoke($"[art] '{sprite}' unreadable: {ex.Message}");
            }
            catch (UnauthorizedAccessException ex)
            {
                log?.Invoke($"[art] '{sprite}' unreadable: {ex.Message}");
            }
        }

        return Extract(paths.GameDir, kind, id, variant, log);
    }

    /// Width/height out of a PNG's IHDR chunk, for a picture that is served as-is. Zero when the
    /// header is not a PNG (the caller has already checked the signature, so this is belt and braces).
    internal static (int Width, int Height) PngSize(byte[] png)
    {
        if (png.Length < 24) return (0, 0);
        int width = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4));
        int height = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4));
        return (Math.Max(width, 0), Math.Max(height, 0));
    }

    /// <summary>
    /// Exports the first candidate that exists in the local cache. Null when none of them is
    /// available (the bundle was never downloaded, or the machine has no game/install cache).
    /// </summary>
    public static ArtworkResult? Extract(string gameDir, string kind, long id, string? variant, Action<string>? log = null)
    {
        log ??= _ => { };

        if (id <= 0) return null;

        foreach (var key in CandidateKeys(kind, id, variant))
        {
            var textureName = TextureNameFor(key);
            var bundles = UnityContentLocator.ResolveCached(gameDir, key, log);
            if (bundles.Count == 0)
            {
                log($"[art] '{key}': no cached bundle");
                continue;
            }

            foreach (var bundle in bundles)
            {
                try
                {
                    var result = ExtractFromBundle(bundle.CachePath, textureName);
                    if (result is null)
                    {
                        log($"[art] '{bundle.CachePath}': texture '{textureName}' not in this bundle");
                        continue;
                    }

                    log($"[art] '{key}' <- {bundle.CachePath} ({result.Width}x{result.Height}, {result.Png.Length} bytes)");
                    return result;
                }
                catch (Exception ex)
                {
                    log($"[art] '{bundle.CachePath}' failed: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        return null;
    }

    /// <summary>Decodes one named Texture2D out of a bundle file. Null when the name is absent.</summary>
    public static ArtworkResult? ExtractFromBundle(string bundlePath, string textureName)
    {
        var manager = new AssetsManager();
        try
        {
            var bundle = manager.LoadBundleFile(bundlePath, unpackIfPacked: false);
            var fileCount = bundle.file.BlockAndDirInfo.DirectoryInfos.Count;

            for (int index = 0; index < fileCount; index++)
            {
                AssetsFileInstance? instance;
                try
                {
                    instance = manager.LoadAssetsFileFromBundle(bundle, index, loadDeps: false);
                }
                catch (Exception)
                {
                    continue; // .resS / non-serialized entries are not assets files
                }

                foreach (var info in instance.file.GetAssetsOfType((int)AssetClassID.Texture2D))
                {
                    // No per-asset disposal: the base field is owned by the manager's template
                    // cache and UnloadAll below releases it with the rest.
                    var baseField = manager.GetBaseField(instance, info);
                    var texture = TextureFile.ReadTextureFile(baseField);
                    if (!string.Equals(texture.m_Name, textureName, StringComparison.Ordinal)) continue;

                    var picture = texture.FillPictureData(instance);
                    var png = EncodePicture(texture, picture);
                    if (png is null) return null;

                    return new ArtworkResult(png, texture.m_Width, texture.m_Height, textureName, bundlePath);
                }
            }

            return null;
        }
        finally
        {
            manager.UnloadAll(unloadClassData: true);
        }
    }

    private static string NormalizeVariant(string? variant) =>
        string.Equals(variant, "gacksung", StringComparison.OrdinalIgnoreCase) ? "gacksung" : "normal";

    /// <summary>
    /// Decoded texture -> PNG bytes. The raw RGBA path (decode to pixels, encode here) is what makes
    /// this affordable: the library's own PNG encoder spends 0.7-0.9 s of zlib on a 1024x1024 E.G.O
    /// CG, against ~0.1 s for <see cref="PngEncoder"/>, with identical pixels. The library encoder is
    /// kept as the fallback for any texture whose raw buffer does not match width*height*4 (a 3D or
    /// array texture, an unsupported format) - a slow picture beats a wrong one.
    /// </summary>
    private static byte[]? EncodePicture(TextureFile texture, byte[] picture)
    {
        int width = texture.m_Width;
        int height = texture.m_Height;

        if (width > 0 && height > 0 && (long)width * height * 4 <= int.MaxValue)
        {
            try
            {
                // DecodeTextureRaw returns rows bottom-up; PngEncoder emits them top-down.
                var rgba = texture.DecodeTextureRaw(picture, useBgra: false);
                if (rgba is { Length: > 0 } && rgba.LongLength == (long)width * height * 4)
                    return PngEncoder.Encode(rgba, width, height, bottomUp: true);
            }
            catch (Exception)
            {
                // Not decodable that way: fall through to the library encoder below.
            }
        }

        using var output = new MemoryStream(picture.Length / 2);
        return texture.DecodeTextureImage(picture, output, ImageExportType.Png, 100)
            ? output.ToArray()
            : null;
    }
}

