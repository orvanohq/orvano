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
