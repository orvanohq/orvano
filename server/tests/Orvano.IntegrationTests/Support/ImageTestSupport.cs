using System.IO.Compression;
using SkiaSharp;

namespace Orvano.IntegrationTests;

/// <summary>Real images for the image transform tests (spec 0049), made and read with SkiaSharp.</summary>
public static class ImageTestSupport
{
    /// <summary>A <paramref name="width"/> by <paramref name="height"/> image: a red left half and a blue right half.</summary>
    public static byte[] Image(int width, int height, SKEncodedImageFormat format = SKEncodedImageFormat.Jpeg, int quality = 90, bool transparent = false)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(transparent ? SKColors.Transparent : SKColors.Red);
            using var paint = new SKPaint { Color = SKColors.Blue };
            canvas.DrawRect(width / 2f, 0, width / 2f, height, paint);
        }

        using var data = bitmap.Encode(format, quality);
        return data.ToArray();
    }

    /// <summary>A real PNG whose header claims <paramref name="width"/> by <paramref name="height"/> (a decompression bomb), CRC fixed.</summary>
    public static byte[] PngDeclaring(int width, int height)
    {
        var bytes = Image(4, 4, SKEncodedImageFormat.Png);
        BigEndian(bytes, 16, width);
        BigEndian(bytes, 20, height);
        BigEndian(bytes, 29, unchecked((int)Crc32(bytes.AsSpan(12, 17))));
        return bytes;
    }

    /// <summary>A real JPEG whose frame header claims <paramref name="width"/> by <paramref name="height"/>.</summary>
    public static byte[] JpegDeclaring(int width, int height)
    {
        var bytes = Image(16, 16);
        var sof = FindMarker(bytes, 0xC0);
        bytes[sof + 5] = (byte)(height >> 8);
        bytes[sof + 6] = (byte)height;
        bytes[sof + 7] = (byte)(width >> 8);
        bytes[sof + 8] = (byte)width;
        return bytes;
    }

    /// <summary>A real lossy WebP whose VP8 frame claims <paramref name="width"/> by <paramref name="height"/> (at most 16,383 a side).</summary>
    public static byte[] WebpDeclaring(int width, int height)
    {
        var bytes = Image(16, 16, SKEncodedImageFormat.Webp);
        if (System.Text.Encoding.ASCII.GetString(bytes, 12, 4) != "VP8 ")
        {
            throw new InvalidOperationException("Expected a simple lossy WebP.");
        }

        bytes[26] = (byte)width;
        bytes[27] = (byte)((width >> 8) & 0x3F);
        bytes[28] = (byte)height;
        bytes[29] = (byte)((height >> 8) & 0x3F);
        return bytes;
    }

    /// <summary>A GIF with a <paramref name="width"/> by <paramref name="height"/> screen and <paramref name="frames"/> 1×1 frames.</summary>
    public static byte[] Gif(int width = 1, int height = 1, int frames = 1)
    {
        var bytes = new List<byte>();
        bytes.AddRange("GIF89a"u8.ToArray());
        bytes.AddRange([(byte)width, (byte)(width >> 8), (byte)height, (byte)(height >> 8), 0x80, 0, 0, 0xFF, 0x00, 0x00, 0x00, 0x00, 0xFF]);
        for (var i = 0; i < frames; i++)
        {
            bytes.AddRange([0x21, 0xF9, 0x04, 0x00, 0x01, 0x00, 0x00, 0x00]);
            bytes.AddRange([0x2C, 0, 0, 0, 0, 1, 0, 1, 0, 0, 0x02, 0x02, 0x44, 0x01, 0x00]);
        }

        bytes.Add(0x3B);
        return [.. bytes];
    }

    /// <summary>A JPEG of <paramref name="width"/> by <paramref name="height"/> with an EXIF orientation tag.</summary>
    public static byte[] JpegWithOrientation(int width, int height, ushort orientation)
    {
        var jpeg = Image(width, height);
        byte[] tiff = [0x4D, 0x4D, 0x00, 0x2A, 0, 0, 0, 8, 0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, (byte)(orientation >> 8), (byte)orientation, 0, 0, 0, 0, 0, 0];
        byte[] exif = [.. "Exif\0\0"u8.ToArray(), .. tiff];
        var length = exif.Length + 2;
        return [jpeg[0], jpeg[1], 0xFF, 0xE1, (byte)(length >> 8), (byte)length, .. exif, .. jpeg[2..]];
    }

    /// <summary>
    /// A PNG written by hand, so the tests reach what Skia's encoder never writes: 16 bit samples, Adam7 interlacing and
    /// any extra chunks (placed before the image data). Opaque RGBA, a red left half and a blue right half.
    /// </summary>
    public static byte[] HandPng(int width, int height, int bitDepth = 8, bool interlaced = false, params (string Type, byte[] Data)[] chunks)
    {
        (int X, int Y, int Dx, int Dy)[] passes = interlaced
            ? [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)]
            : [(0, 0, 1, 1)];
        var raw = new MemoryStream();
        foreach (var (x0, y0, dx, dy) in passes)
        {
            var columns = (width - x0 + dx - 1) / dx;
            var rows = (height - y0 + dy - 1) / dy;
            if (columns <= 0 || rows <= 0)
            {
                continue;
            }

            for (var row = 0; row < rows; row++)
            {
                raw.WriteByte(0);
                for (var column = 0; column < columns; column++)
                {
                    byte[] rgba = x0 + (column * dx) < width / 2 ? [255, 0, 0, 255] : [0, 0, 255, 255];
                    foreach (var sample in rgba)
                    {
                        raw.WriteByte(sample);
                        if (bitDepth == 16)
                        {
                            raw.WriteByte(sample);
                        }
                    }
                }
            }
        }

        var header = new byte[13];
        BigEndian(header, 0, width);
        BigEndian(header, 4, height);
        header[8] = (byte)bitDepth;
        header[9] = 6;
        header[12] = (byte)(interlaced ? 1 : 0);
        var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WriteChunk(png, "IHDR", header);
        foreach (var (type, data) in chunks)
        {
            WriteChunk(png, type, data);
        }

        WriteChunk(png, "IDAT", Deflate(raw.ToArray()));
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    /// <summary>A real ICC profile (Display P3), taken from the iCCP chunk Skia writes for a P3 PNG.</summary>
    public static byte[] DisplayP3Profile()
    {
        using var space = SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Srgb, SKColorSpaceXyz.DisplayP3);
        using var bitmap = new SKBitmap(new SKImageInfo(2, 2, SKColorType.Rgba8888, SKAlphaType.Premul, space));
        bitmap.Erase(SKColors.Red);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        var png = data.ToArray();
        for (var at = 8; at < png.Length - 12;)
        {
            var length = (png[at] << 24) | (png[at + 1] << 16) | (png[at + 2] << 8) | png[at + 3];
            if (System.Text.Encoding.ASCII.GetString(png, at + 4, 4) == "iCCP")
            {
                var body = png.AsSpan(at + 8, length);
                var compressed = body[(body.IndexOf((byte)0) + 2)..].ToArray();
                using var inflate = new ZLibStream(new MemoryStream(compressed), CompressionMode.Decompress);
                var profile = new MemoryStream();
                inflate.CopyTo(profile);
                return profile.ToArray();
            }

            at += 12 + length;
        }

        throw new InvalidOperationException("Skia wrote no iCCP chunk.");
    }

    /// <summary>The body of a PNG iCCP chunk holding <paramref name="profile"/>.</summary>
    public static byte[] IccpChunk(byte[] profile) => [.. "icc"u8.ToArray(), 0, 0, .. Deflate(profile)];

    /// <summary>
    /// An extended WebP (VP8X) around Skia's simple lossy frame: with an ICCP chunk when <paramref name="profile"/> is set, or
    /// an animation of that one frame on a <paramref name="canvasWidth"/> by <paramref name="canvasHeight"/> canvas.
    /// </summary>
    public static byte[] ExtendedWebp(byte[]? profile = null, bool animated = false, int canvasWidth = 16, int canvasHeight = 16)
    {
        var simple = Image(16, 16, SKEncodedImageFormat.Webp);
        var frame = simple[12..];
        var body = new MemoryStream();
        body.Write("WEBP"u8);
        var flags = (byte)((profile is null ? 0 : 0x20) | (animated ? 0x02 : 0));
        WriteRiffChunk(body, "VP8X", [flags, 0, 0, 0, .. Le24(canvasWidth - 1), .. Le24(canvasHeight - 1)]);
        if (profile is not null)
        {
            WriteRiffChunk(body, "ICCP", profile);
        }

        if (animated)
        {
            WriteRiffChunk(body, "ANIM", [255, 255, 255, 255, 0, 0]);
            WriteRiffChunk(body, "ANMF", [.. Le24(0), .. Le24(0), .. Le24(15), .. Le24(15), .. Le24(100), 0, .. frame]);
        }
        else
        {
            body.Write(frame);
        }

        var riff = new MemoryStream();
        riff.Write("RIFF"u8);
        riff.Write(BitConverter.GetBytes((int)body.Length));
        riff.Write(body.ToArray());
        return riff.ToArray();
    }

    private static byte[] Le24(int value) => [(byte)value, (byte)(value >> 8), (byte)(value >> 16)];

    private static void WriteRiffChunk(Stream stream, string type, byte[] data)
    {
        stream.Write(System.Text.Encoding.ASCII.GetBytes(type));
        stream.Write(BitConverter.GetBytes(data.Length));
        stream.Write(data);
        if (data.Length % 2 == 1)
        {
            stream.WriteByte(0);
        }
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        var length = new byte[4];
        BigEndian(length, 0, data.Length);
        stream.Write(length);
        byte[] typed = [.. System.Text.Encoding.ASCII.GetBytes(type), .. data];
        stream.Write(typed);
        var crc = new byte[4];
        BigEndian(crc, 0, unchecked((int)Crc32(typed)));
        stream.Write(crc);
    }

    private static byte[] Deflate(byte[] data)
    {
        var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(data);
        }

        return output.ToArray();
    }

    private static int FindMarker(byte[] bytes, byte marker)
    {
        for (var i = 2; i < bytes.Length - 1; i++)
        {
            if (bytes[i] == 0xFF && bytes[i + 1] == marker)
            {
                return i;
            }
        }

        throw new InvalidOperationException("Marker not found.");
    }

    private static void BigEndian(byte[] bytes, int offset, int value)
    {
        bytes[offset] = (byte)(value >> 24);
        bytes[offset + 1] = (byte)(value >> 16);
        bytes[offset + 2] = (byte)(value >> 8);
        bytes[offset + 3] = (byte)value;
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return ~crc;
    }

    /// <summary>The format, width and height of encoded image bytes.</summary>
    public static (SKEncodedImageFormat Format, int Width, int Height) Read(byte[] bytes)
    {
        using var codec = SKCodec.Create(new MemoryStream(bytes)) ?? throw new InvalidOperationException("Not an image.");
        return (codec.EncodedFormat, codec.Info.Width, codec.Info.Height);
    }

    /// <summary>The colour of one pixel of encoded image bytes.</summary>
    public static SKColor PixelAt(byte[] bytes, int x, int y)
    {
        using var bitmap = SKBitmap.Decode(bytes) ?? throw new InvalidOperationException("Not an image.");
        return bitmap.GetPixel(x, y);
    }
}
