using System.Formats.Tar;
using System.Text;
using Orvano.Wire.Sandbox;

namespace Orvano.Modules.Functions.Builds;

/// <summary>One file of an inline deploy, decoded: its checked path, bytes and whether it is executable.</summary>
internal sealed record InlineFile(string Path, byte[] Content, bool Executable);

/// <summary>
/// Writes the files of an inline deploy (spec 0060, AC-3) as the same plain tar <see cref="SourcePackage"/> writes for
/// an upload: each path checked through the shared <see cref="SourcePaths"/>, parent folders made (<c>0755</c>), files
/// <c>0644</c> or <c>0755</c>, no owners, the Unix epoch as every time. No refusal quotes a file's content.
/// </summary>
internal static class InlineSource
{
    public const int MaxFiles = 1000;

    private const UnixFileMode FolderMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private const UnixFileMode FileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    /// <summary>
    /// Decodes one file's content: <c>utf8</c> (the default) as UTF-8 bytes, <c>base64</c> decoded. Throws
    /// <see cref="SourceRefusedException"/> naming the file by its position, never its content.
    /// </summary>
    public static InlineFile Decode(int index, string? path, string? content, string? encoding, bool executable)
    {
        if (path is null || SourcePaths.Clean(path) is not { Length: > 0 } clean || clean != path)
        {
            throw new SourceRefusedException(
                $"files[{index}].path is empty, absolute, ends in /, has a .., . or empty segment, a backslash or a control character, or is over {SourcePaths.MaxPathBytes} bytes");
        }

        if (content is null)
        {
            throw new SourceRefusedException($"files[{index}].content is missing");
        }

        byte[] bytes;
        switch (encoding ?? "utf8")
        {
            case "utf8":
                bytes = Encoding.UTF8.GetBytes(content);
                break;
            case "base64":
                try
                {
                    bytes = Convert.FromBase64String(content);
                }
                catch (FormatException)
                {
                    throw new SourceRefusedException($"files[{index}].content is not valid base64");
                }

                break;
            default:
                throw new SourceRefusedException($"files[{index}].encoding is utf8 or base64");
        }

        return new InlineFile(path, bytes, executable);
    }

    /// <summary>Writes the tar to <paramref name="output"/>, which counts against <paramref name="maxSourceBytes"/>.</summary>
    /// <exception cref="SourceRefusedException">A path is twice, or both a file and a folder.</exception>
    /// <exception cref="SourceTooLargeException">The tar passes the cap.</exception>
    public static async Task<PackedSource> PackAsync(IReadOnlyList<InlineFile> files, Stream output, long maxSourceBytes, int maxEntries,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        var paths = new SourcePaths(maxEntries);
        using var hashed = new HashingStream(output, maxSourceBytes);
        var writer = new TarWriter(hashed, TarEntryFormat.Gnu, leaveOpen: true);
        await using (writer.ConfigureAwait(false))
        {
            try
            {
                foreach (var file in files)
                {
                    paths.CountEntry();
                    foreach (var folder in paths.AddFile(file.Path))
                    {
                        paths.CountEntry();
                        await writer.WriteEntryAsync(new GnuTarEntry(TarEntryType.Directory, folder + "/") { Mode = FolderMode, ModificationTime = DateTimeOffset.UnixEpoch },
                            cancellationToken).ConfigureAwait(false);
                    }

                    using var data = new MemoryStream(file.Content, writable: false);
                    await writer.WriteEntryAsync(new GnuTarEntry(TarEntryType.RegularFile, file.Path)
                    {
                        Mode = file.Executable ? FolderMode : FileMode,
                        ModificationTime = DateTimeOffset.UnixEpoch,
                        DataStream = data,
                    }, cancellationToken).ConfigureAwait(false);
                }

                paths.Finish();
            }
            catch (SourcePathException e)
            {
                throw new SourceRefusedException(e.Message);
            }
        }

        await hashed.FlushAsync(cancellationToken).ConfigureAwait(false);
        return new PackedSource(SourceFormat.Inline, hashed.Written, hashed.Sha256(), paths.Count);
    }
}
