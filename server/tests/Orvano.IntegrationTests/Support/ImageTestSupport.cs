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
