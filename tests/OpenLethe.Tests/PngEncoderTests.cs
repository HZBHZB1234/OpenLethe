using System.IO.Compression;
using System.Text;
using OpenLethe.Server.Extraction;

/// The hand-rolled PNG writer replaced the library's encoder because that one spends 0.7-0.9 s of
/// zlib on a 1024x1024 E.G.O CG. A faster encoder is only an improvement if it produces the *same
/// pixels*, and the failure modes here are silent (a wrong filter = a garbled picture, a wrong row
/// order = an upside-down one), so this decodes what it wrote and compares.
public class PngEncoderTests
{
    [Fact]
    public void Encode_RoundTripsBottomUpRgba_ToTopDownPixels()
    {
        const int width = 3;
        const int height = 2;

        // Two rows, deliberately distinct per row and per pixel so a filter or order mistake shows.
        // Source is bottom-up (the order DecodeTextureRaw hands over), so row 0 is the BOTTOM row.
        byte[] bottomUp =
        [
            10, 20, 30, 255,   40, 50, 60, 255,   70, 80, 90, 255,     // bottom row
            1, 2, 3, 255,      4, 5, 6, 128,      7, 8, 9, 0,          // top row
        ];

        var png = PngEncoder.Encode(bottomUp, width, height, bottomUp: true);

        var (pngWidth, pngHeight, colourType, pixels) = Decode(png);
        Assert.Equal(width, pngWidth);
        Assert.Equal(height, pngHeight);
        Assert.Equal(6, colourType); // truecolour + alpha

        // Top-down order: the top row (source row 1) first.
        byte[] expected =
        [
            1, 2, 3, 255,   4, 5, 6, 128,   7, 8, 9, 0,
            10, 20, 30, 255,   40, 50, 60, 255,   70, 80, 90, 255,
        ];
        Assert.Equal(expected, pixels);
    }

    [Fact]
    public void Encode_KeepsTransparency()
    {
        // The E.G.O illustrations are cut out of a rounded frame (~22% of the texture is
        // transparent), which is the reason this stays PNG instead of the cheaper JPEG.
        byte[] rgba = [0, 0, 0, 0, 255, 255, 255, 0, 12, 34, 56, 255, 78, 90, 12, 7];

        var (_, _, _, pixels) = Decode(PngEncoder.Encode(rgba, 2, 2));

        Assert.Equal(rgba, pixels);
    }

    [Fact]
    public void Encode_RejectsABufferThatIsNotWidthTimesHeightRgba()
    {
        Assert.Throws<ArgumentException>(() => PngEncoder.Encode(new byte[15], 2, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => PngEncoder.Encode(new byte[16], 0, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => PngEncoder.Encode(new byte[16], 2, 0));
    }

    [Fact]
    public void Encode_AcceptsATopDownBufferToo()
    {
        byte[] topDown = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];

        var (_, _, _, pixels) = Decode(PngEncoder.Encode(topDown, 2, 2, bottomUp: false));

        Assert.Equal(topDown, pixels);
    }

    /// <summary>
    /// Walks the chunks, inflates IDAT and undoes the "Up" filter - i.e. an independent reader, not
    /// a copy of the writer's logic.
    /// </summary>
    private static (int Width, int Height, int ColourType, byte[] Pixels) Decode(byte[] png)
    {
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png.Take(8).ToArray());

        int width = 0, height = 0, colourType = 0;
        using var idat = new MemoryStream();

        int pos = 8;
        while (pos + 8 <= png.Length)
        {
            int length = (int)ReadUInt32BigEndian(png, pos);
            string type = Encoding.ASCII.GetString(png, pos + 4, 4);
            int dataStart = pos + 8;

            if (type == "IHDR")
            {
                width = (int)ReadUInt32BigEndian(png, dataStart);
                height = (int)ReadUInt32BigEndian(png, dataStart + 4);
                Assert.Equal(8, png[dataStart + 8]);       // bit depth
                colourType = png[dataStart + 9];
            }
            else if (type == "IDAT")
            {
                idat.Write(png, dataStart, length);
            }
            else if (type == "IEND")
            {
                break;
            }

            pos = dataStart + length + 4; // payload + CRC
        }

        idat.Position = 0;
        using var inflated = new MemoryStream();
        using (var zlib = new ZLibStream(idat, CompressionMode.Decompress)) zlib.CopyTo(inflated);
        var filtered = inflated.ToArray();

        int stride = width * 4;
        Assert.Equal((long)height * (stride + 1), filtered.LongLength);

        var pixels = new byte[(long)width * height * 4];
        for (int y = 0; y < height; y++)
        {
            int rowStart = y * (stride + 1);
            Assert.Equal(2, filtered[rowStart]); // "Up", the only filter this writer emits
            for (int i = 0; i < stride; i++)
            {
                byte above = y > 0 ? pixels[(y - 1) * stride + i] : (byte)0;
                pixels[y * stride + i] = (byte)(filtered[rowStart + 1 + i] + above);
            }
        }

        return (width, height, colourType, pixels);
    }

    private static uint ReadUInt32BigEndian(byte[] data, int offset) =>
        (uint)((data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3]);
}
