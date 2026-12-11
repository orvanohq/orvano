using Orvano.Wire.Errors;
using SkiaSharp;

namespace Orvano.Modules.Storage.Transforms;

/// <summary>A transform refused with a <c>422</c> (spec 0049, AC-5 and AC-7).</summary>
internal sealed class TransformRefusedException(ErrorDefinition error, string detail) : Exception(detail)
{
    public ErrorDefinition Error { get; } = error;
}

/// <summary>
/// The pixel work of spec 0049 on Skia, synchronous and CPU bound (AC-3 to AC-5, AC-7). It reads the header first and
/// refuses over the caps before a pixel is decoded, decodes only frame 0 at the smallest decoder scale that is still big
/// enough, converts to sRGB, applies the orientation, crops, halves with linear filtering while the remaining factor is
/// above 2, finishes with Mitchell cubic, flattens on white for JPEG and encodes with no metadata. Any change here that
/// changes the bytes for the same input bumps <see cref="TransformPlan.Engine"/>.
/// </summary>
internal static class ImageTransformer
{
    /// <summary>
    /// Transforms the image in the first <paramref name="length"/> bytes of <paramref name="input"/> by <paramref name="plan"/>
    /// and writes the encoded result to <paramref name="output"/>. Throws <see cref="TransformRefusedException"/> for a
    /// <c>422</c>; any other exception is a failure.
    /// </summary>
    public static TransformLayout Run(byte[] input, int length, TransformPlan plan, TransformOptions caps, Stream output)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(caps);
        ArgumentNullException.ThrowIfNull(output);

        using var data = SKData.CreateCopy(input.AsSpan(0, length));
        using var codec = SKCodec.Create(data) ?? throw Unsupported("The file's bytes cannot be read as an image.");
        if (codec.EncodedFormat != Expected(plan.Source))
        {
            throw Unsupported("The file's bytes are not the image type it was stored as.");
        }

        // The header alone: no pixel is decoded before the caps pass (AC-7). A GIF's size is its logical screen.
        var info = codec.Info;
        long width = info.Width;
        long height = info.Height;
        if (width < 1 || height < 1)
        {
            throw Unsupported("The image has no pixels.");
        }

        if (width * height > caps.MaxInputPixels)
        {
            throw TooLarge($"The image is {width}x{height} pixels, over the limit of {caps.MaxInputPixels} pixels (Storage:Transforms:MaxInputPixels).");
        }

        var origin = codec.EncodedOrigin;
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var (orientedWidth, orientedHeight) = swap ? (height, width) : (width, height);
        var layout = TransformGeometry.Layout(orientedWidth, orientedHeight, plan.BoxWidth, plan.BoxHeight, plan.Fit);
        if (layout.Pixels > caps.MaxOutputPixels)
        {
            throw TooLarge($"The output would be {layout.Width}x{layout.Height} pixels, over the limit of {caps.MaxOutputPixels} pixels (Storage:Transforms:MaxOutputPixels).");
        }

        using var oriented = Decode(codec, plan.Source, layout, origin, swap);
        var crop = CropIn(oriented, layout, orientedWidth, orientedHeight);
        using var cropped = new SKBitmap();
        if (!oriented.ExtractSubset(cropped, crop))
        {
            throw new InvalidOperationException("The crop of the decoded image failed.");
        }

        using var resized = Resize(cropped, (int)layout.Width, (int)layout.Height);
        using var final = plan.Output == OutputFormat.Jpeg ? FlattenOnWhite(resized ?? cropped) : null;
        var encoded = final ?? resized ?? cropped;
        using var pixmap = encoded.PeekPixels() ?? throw new InvalidOperationException("The result has no pixels.");
        var written = plan.Output switch
        {
            OutputFormat.Jpeg => pixmap.Encode(output, new SKJpegEncoderOptions(plan.Quality, SKJpegEncoderDownsample.Downsample420, SKJpegEncoderAlphaOption.Ignore)),
            OutputFormat.Png => pixmap.Encode(output, SKPngEncoderOptions.Default),
            _ => pixmap.Encode(output, new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossy, plan.Quality)),
        };
        if (!written)
        {
            throw new InvalidOperationException("The encoder wrote nothing.");
        }

        return layout;
    }

    private static SKEncodedImageFormat Expected(SourceFormat source) => source switch
    {
        SourceFormat.Jpeg => SKEncodedImageFormat.Jpeg,
        SourceFormat.Png => SKEncodedImageFormat.Png,
        SourceFormat.Webp => SKEncodedImageFormat.Webp,
        _ => SKEncodedImageFormat.Gif,
    };

    /// <summary>
    /// Decodes frame 0 into sRGB at the smallest decoder scale that keeps both sides at or above what the output needs
    /// (JPEG and WebP only; others decode whole), then draws it oriented onto an untagged bitmap, so no colour profile
    /// reaches the encoder.
    /// </summary>
    private static SKBitmap Decode(SKCodec codec, SourceFormat source, TransformLayout layout, SKEncodedOrigin origin, bool swap)
    {
        var info = codec.Info;
        var size = new SKSizeI(info.Width, info.Height);
        var needed = Math.Max((double)layout.Width / layout.CropWidth, (double)layout.Height / layout.CropHeight);
        if (needed < 1 && source is SourceFormat.Jpeg or SourceFormat.Webp)
        {
            var scaled = codec.GetScaledDimensions((float)needed);
            if (scaled.Width >= 1 && scaled.Height >= 1 && scaled.Width <= info.Width && scaled.Height <= info.Height
                && scaled.Width >= Math.Ceiling(info.Width * needed) && scaled.Height >= Math.Ceiling(info.Height * needed))
            {
                size = scaled;
            }
        }

        var decodeInfo = new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
        using var decoded = new SKBitmap(decodeInfo);
        if (decoded.GetPixels() == IntPtr.Zero)
        {
            throw new InvalidOperationException("The decode buffer could not be allocated.");
        }

        decoded.Erase(SKColors.Transparent);
        var result = codec.GetPixels(decodeInfo, decoded.GetPixels(), decodeInfo.RowBytes, new SKCodecOptions(0));
        if (result != SKCodecResult.Success)
        {
            throw Unsupported($"The image could not be decoded ({result}).");
        }

        var (width, height) = swap ? (size.Height, size.Width) : (size.Width, size.Height);
        var oriented = NewBitmap(width, height);
        using var canvas = new SKCanvas(oriented);
        canvas.Clear(SKColors.Transparent);
        canvas.SetMatrix(OrientationMatrix(origin, size.Width, size.Height));
        using var paint = new SKPaint { BlendMode = SKBlendMode.Src };
        canvas.DrawBitmap(decoded, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest), paint);
        canvas.Flush();
        return oriented;
    }

    /// <summary>Maps the decoded image onto the oriented one for each EXIF orientation.</summary>
    internal static SKMatrix OrientationMatrix(SKEncodedOrigin origin, int width, int height) => origin switch
    {
        SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, width, 0, 1, 0, 0, 0, 1),
        SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, width, 0, -1, height, 0, 0, 1),
        SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, height, 0, 0, 1),
        SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightTop => new SKMatrix(0, -1, height, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, height, -1, 0, width, 0, 0, 1),
        SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, width, 0, 0, 1),
        _ => SKMatrix.Identity,
    };

    /// <summary>The layout's crop, scaled from source pixels to the decoded (and oriented) bitmap, inside its bounds.</summary>
    private static SKRectI CropIn(SKBitmap oriented, TransformLayout layout, long sourceWidth, long sourceHeight)
    {
        var fx = (double)oriented.Width / sourceWidth;
        var fy = (double)oriented.Height / sourceHeight;
        var x = (int)Math.Min(oriented.Width - 1, Math.Floor(layout.CropX * fx));
        var y = (int)Math.Min(oriented.Height - 1, Math.Floor(layout.CropY * fy));
        var w = (int)Math.Clamp(TransformGeometry.AtLeastOne(layout.CropWidth * fx), 1, oriented.Width - x);
        var h = (int)Math.Clamp(TransformGeometry.AtLeastOne(layout.CropHeight * fy), 1, oriented.Height - y);
        return new SKRectI(x, y, x + w, y + h);
    }

    /// <summary>
    /// Halves each side with linear filtering while it is more than twice the target, then Mitchell cubic to the exact
    /// size. Answers <see langword="null"/> when the source is already the target size.
    /// </summary>
    private static SKBitmap? Resize(SKBitmap source, int width, int height)
    {
        if (source.Width == width && source.Height == height)
        {
            return null;
        }

        SKBitmap? owned = null;
        var current = source;
        try
        {
            while (current.Width > 2 * width || current.Height > 2 * height)
            {
                var nextWidth = current.Width > 2 * width ? (current.Width + 1) / 2 : current.Width;
                var nextHeight = current.Height > 2 * height ? (current.Height + 1) / 2 : current.Height;
                var next = NewBitmap(nextWidth, nextHeight);
                if (!current.ScalePixels(next, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None)))
                {
                    next.Dispose();
                    throw new InvalidOperationException("Halving the image failed.");
                }

                owned?.Dispose();
                owned = next;
                current = next;
            }

            if (current.Width == width && current.Height == height)
            {
                var done = owned;
                owned = null;
                return done;
            }

            var result = NewBitmap(width, height);
            if (!current.ScalePixels(result, new SKSamplingOptions(SKCubicResampler.Mitchell)))
            {
                result.Dispose();
                throw new InvalidOperationException("Resizing the image failed.");
            }

            return result;
        }
        finally
        {
            owned?.Dispose();
        }
    }

    private static SKBitmap FlattenOnWhite(SKBitmap source)
    {
        var flat = NewBitmap(source.Width, source.Height);
        using var canvas = new SKCanvas(flat);
        canvas.Clear(SKColors.White);
        canvas.DrawBitmap(source, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest));
        canvas.Flush();
        return flat;
    }

    /// <summary>An untagged (no colour space) RGBA bitmap, so no profile is written; throws when it cannot be allocated.</summary>
    private static SKBitmap NewBitmap(int width, int height)
    {
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (bitmap.GetPixels() == IntPtr.Zero)
        {
            bitmap.Dispose();
            throw new InvalidOperationException("A bitmap could not be allocated.");
        }

        return bitmap;
    }

    private static TransformRefusedException Unsupported(string detail) => new(StorageErrors.TransformUnsupported, detail);

    private static TransformRefusedException TooLarge(string detail) => new(StorageErrors.ImageTooLarge, detail);
}
