namespace Orvano.Modules.Backups.Targets;

/// <summary>
/// The size of each part of one file's multipart upload (spec 0092, AC-4). S3 takes at most 10,000 parts, and some stores
/// (Cloudflare R2) want every part but the last to be the same size. So the size is chosen from how large the file is
/// expected to be, and its first <paramref name="Same"/> parts all have it; only a file that turns out larger than that
/// gets growing parts, which double every <paramref name="Doubling"/> parts. An upload holds one part in memory.
/// </summary>
/// <param name="Size">The size of the first <paramref name="Same"/> parts, in bytes.</param>
/// <param name="Same">How many parts have the same size.</param>
/// <param name="Doubling">How many parts after those share each doubled size.</param>
internal readonly record struct PartPlan(int Size, int Same = PartPlan.SameParts, int Doubling = 250)
{
    /// <summary>The most parts S3 takes.</summary>
    public const int MaxParts = 10_000;

    /// <summary>The smallest part size a plan chooses: 16 MiB.</summary>
    public const int Smallest = 16 * MiB;

    /// <summary>The largest part size: 1 GiB.</summary>
    public const int Largest = 1024 * MiB;

    private const int SameParts = 8_000;

    private const int MiB = 1024 * 1024;

    /// <summary>The plan for a file of about <paramref name="expected"/> bytes: whole MiB, so that it fits in the parts of the same size.</summary>
    public static PartPlan For(long expected)
    {
        var size = (expected + SameParts - 1) / SameParts;
        return new((int)Math.Clamp((size + MiB - 1) / MiB * MiB, Smallest, Largest));
    }

    /// <summary>The size of part <paramref name="number"/>, counted from 1.</summary>
    public int SizeOf(int number) => number <= Same ? Size : (int)Math.Min((long)Size << Math.Min((number - Same - 1) / Doubling + 1, 30), Largest);
}
