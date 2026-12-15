using Orvano.Infrastructure.Archives;

namespace Orvano.Modules.Functions.Builds;

/// <summary>
/// Writes the files of an inline deploy (spec 0060, AC-3) as the same plain tar <see cref="SourcePackage"/> writes for
/// an upload, through the shared <see cref="InlineFiles"/> (spec 0090 moved the decode and the tar writer there, for
/// Sites' <c>site.deploy</c>). No refusal quotes a file's content.
/// </summary>
internal static class InlineSource
{
    public const int MaxFiles = InlineFiles.MaxFiles;

    /// <summary>Decodes one file's content; throws <see cref="SourceRefusedException"/> naming the file by its position.</summary>
    public static InlineFile Decode(int index, string? path, string? content, string? encoding, bool executable)
    {
        try
        {
            return InlineFiles.Decode(index, path, content, encoding, executable);
        }
        catch (InlineFileRefusedException e)
        {
            throw new SourceRefusedException(e.Message);
        }
    }

    /// <summary>Writes the tar to <paramref name="output"/>, which counts against <paramref name="maxSourceBytes"/>.</summary>
    /// <exception cref="SourceRefusedException">A path is twice, or both a file and a folder.</exception>
    /// <exception cref="SourceTooLargeException">The tar passes the cap.</exception>
    public static async Task<PackedSource> PackAsync(IReadOnlyList<InlineFile> files, Stream output, long maxSourceBytes, int maxEntries,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        using var hashed = new HashingStream(output, maxSourceBytes);
        int entries;
        try
        {
            entries = await InlineFiles.WriteTarAsync(files, hashed, maxEntries, cancellationToken).ConfigureAwait(false);
        }
        catch (InlineFileRefusedException e)
        {
            throw new SourceRefusedException(e.Message);
        }

        await hashed.FlushAsync(cancellationToken).ConfigureAwait(false);
        return new PackedSource(SourceFormat.Inline, hashed.Written, hashed.Sha256(), entries);
    }
}
