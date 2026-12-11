using System.Buffers.Binary;
using System.IO.Compression;

namespace OpenLethe.Server.Extraction;

/// <summary>
/// Minimal PNG writer (8-bit RGBA, one "Up" filter per row, zlib at
/// <see cref="CompressionLevel.Fastest"/>) for textures decoded to raw pixels.
///
/// Why not the encoder that ships with AssetsTools.NET.Texture (stb_image_write)? Measured on this
/// machine, 1024x1024 DXT5 E.G.O CG - the heaviest picture the save editor shows:
///
///     stb PNG (DecodeTextureImage)      660-920 ms   1,008,874 B
///     stb BMP (DecodeTextureImage)       82- 96 ms   4,194,426 B
///     DecodeTextureRaw + this writer     50-131 ms   1,182,052 B   <- pixels identical to stb PNG
///
/// So the picture costs an order of magnitude less CPU for ~17% more bytes. JPEG would be faster
/// still (110 ms) but has no alpha channel, and the E.G.O illustrations are cut out of a rounded
/// frame (about 22% of that texture is transparent), so JPEG would paint the cut-out black.
///
/// The output is deliberately plain - colour type 6, no interlacing, no ancillary chunks - because
/// it is only ever fed to a browser.
internal static class PngEncoder
{
    private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>
    /// Encodes <paramref name="rgba"/> (4 bytes per pixel) as a PNG.
    /// </summary>
    /// <param name="bottomUp">
    /// True when the source rows are stored bottom-up, which is what
    /// <c>TextureFile.DecodeTextureRaw</c> returns; the writer emits them top-down either way, one
    /// row at a time, so neither orientation needs an intermediate copy.
    /// </param>
    public static byte[] Encode(byte[] rgba, int width, int height, bool bottomUp = false)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));

        long expected = (long)width * height * 4;
        if (rgba.LongLength != expected)
            throw new ArgumentException($"expected {expected} bytes of RGBA for {width}x{height}, got {rgba.LongLength}",
                nameof(rgba));

        int stride = width * 4;
        var filtered = new byte[(long)height * (stride + 1)];

        for (int y = 0; y < height; y++)
        {
            int dst = y * (stride + 1);
            int src = (bottomUp ? height - 1 - y : y) * stride;
            // "Up" (filter type 2): every byte minus the byte above it. It is one subtraction per
            // channel and beats "None" on artwork by a few hundred kilobytes here.
            int up = bottomUp ? src + stride : src - stride;

            filtered[dst] = 2;
            for (int i = 0; i < stride; i++)
            {
                byte above = y > 0 ? rgba[up + i] : (byte)0;
                filtered[dst + 1 + i] = (byte)(rgba[src + i] - above);
            }
        }

        using var output = new MemoryStream(filtered.Length / 2);
        output.Write(Signature);

        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)height);
        header[8] = 8;  // bit depth
        header[9] = 6;  // colour type: truecolour with alpha
        WriteChunk(output, "IHDR", header);

        using (var compressed = new MemoryStream(filtered.Length / 3))
        {
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
                zlib.Write(filtered, 0, filtered.Length);

            WriteChunk(output, "IDAT", compressed.ToArray());
        }

        WriteChunk(output, "IEND", []);
        return output.ToArray();
    }

    private static void WriteChunk(Stream output, string type, byte[] payload)
    {
        Span<byte> head = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(head, (uint)payload.Length);
        for (int i = 0; i < 4; i++) head[4 + i] = (byte)type[i];
        output.Write(head);
        output.Write(payload);

        // The CRC covers the type and the payload, not the length.
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < 4; i++) crc = Crc32Step(crc, (byte)type[i]);
        foreach (byte b in payload) crc = Crc32Step(crc, b);
        crc ^= 0xFFFFFFFFu;

        Span<byte> tail = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(tail, crc);
        output.Write(tail);
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }

        return table;
    }

    private static uint Crc32Step(uint crc, byte value) => CrcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
}
