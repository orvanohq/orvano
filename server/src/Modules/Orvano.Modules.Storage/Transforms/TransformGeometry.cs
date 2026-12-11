namespace Orvano.Modules.Storage.Transforms;

/// <summary>Where an output comes from in the (oriented) source, and its size (spec 0049, AC-3).</summary>
/// <param name="CropX">The crop's left edge in source pixels.</param>
/// <param name="CropY">The crop's top edge in source pixels.</param>
/// <param name="CropWidth">The crop's width in source pixels.</param>
/// <param name="CropHeight">The crop's height in source pixels.</param>
/// <param name="Width">The output's width.</param>
/// <param name="Height">The output's height.</param>
internal readonly record struct TransformLayout(long CropX, long CropY, long CropWidth, long CropHeight, long Width, long Height)
{
    public long Pixels => Width * Height;
}

/// <summary>The size rules of spec 0049, AC-3, as pure functions in 64 bit and double arithmetic. Never enlarges.</summary>
internal static class TransformGeometry
{
    /// <summary>
    /// The layout for a source of <paramref name="width"/>×<paramref name="height"/> (after orientation) in the box
    /// (<paramref name="boxWidth"/>, <paramref name="boxHeight"/>) with <paramref name="fit"/>.
    /// </summary>
    public static TransformLayout Layout(long width, long height, long boxWidth, long boxHeight, TransformFit fit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(boxWidth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(boxHeight, 1);
        switch (fit)
        {
            case TransformFit.Fill:
                return new TransformLayout(0, 0, width, height, Math.Min(boxWidth, width), Math.Min(boxHeight, height));
            case TransformFit.Contain:
                {
                    var s = Math.Min(Math.Min((double)boxWidth / width, (double)boxHeight / height), 1d);
                    return new TransformLayout(0, 0, width, height, AtLeastOne(width * s), AtLeastOne(height * s));
                }

            default:
                {
                    var s = Math.Max((double)boxWidth / width, (double)boxHeight / height);
                    double outWidth = boxWidth;
                    double outHeight = boxHeight;
                    if (s > 1)
                    {
                        outWidth = boxWidth / s;
                        outHeight = boxHeight / s;
                        s = 1;
                    }

                    var w = AtLeastOne(outWidth);
                    var h = AtLeastOne(outHeight);
                    var cropWidth = Math.Min(width, AtLeastOne(w / s));
                    var cropHeight = Math.Min(height, AtLeastOne(h / s));
                    return new TransformLayout((width - cropWidth) / 2, (height - cropHeight) / 2, cropWidth, cropHeight, w, h);
                }
        }
    }

    /// <summary>Rounds half away from zero, at least 1.</summary>
    public static long AtLeastOne(double value) => Math.Max(1L, (long)Math.Round(value, MidpointRounding.AwayFromZero));
}
