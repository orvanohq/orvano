using System.Formats.Tar;
using System.Text;
using Orvano.Wire.Sandbox;

namespace Orvano.Infrastructure.Archives;

// Shared by Functions' function.deploy (spec 0060) and Sites' site.deploy (spec 0090), as ZipDirectory is shared by the
// two archive readers.

/// <summary>One file of an inline deploy, decoded: its checked path, bytes and whether it is executable.</summary>
/// <param name="Path">The relative path, already checked by <see cref="SourcePaths.Clean"/>.</param>
/// <param name="Content">The decoded bytes.</param>
/// <param name="Executable">Whether the file is written with mode <c>0755</c> instead of <c>0644</c>.</param>
public sealed record InlineFile(string Path, byte[] Content, bool Executable);

/// <summary>An inline file breaks a rule. The message names the file by its position or path, never its content.</summary>
/// <param name="rule">The rule, in words.</param>
public sealed class InlineFileRefusedException(string rule) : Exception(rule);

/// <summary>
/// Decodes the files of an inline deploy and writes them as a plain tar (spec 0060, AC-3; spec 0090, AC-16): each path
/// checked through the shared <see cref="SourcePaths"/>, parent folders made (<c>0755</c>), files <c>0644</c> or
/// <c>0755</c>, no owners (uid and gid 0), the Unix epoch as every time, in the GNU format and in the given order, so the
/// same files always make the same bytes. No refusal quotes a file's content.
/// </summary>
public static class InlineFiles
{
    /// <summary>The most files one inline deploy holds.</summary>
    public const int MaxFiles = 1000;

    private const UnixFileMode FolderMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private const UnixFileMode FileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    /// <summary>
    /// Decodes one file's content: <c>utf8</c> (the default) as UTF-8 bytes, <c>base64</c> decoded. Throws
    /// <see cref="InlineFileRefusedException"/> naming the file by its position, never its content.
    /// </summary>
    public static InlineFile Decode(int index, string? path, string? content, string? encoding, bool executable)
    {
        if (path is null || SourcePaths.Clean(path) is not { Length: > 0 } clean || clean != path)
        {
            throw new InlineFileRefusedException(
                $"files[{index}].path is empty, absolute, ends in /, has a .., . or empty segment, a backslash or a control character, or is over {SourcePaths.MaxPathBytes} bytes");
        }

        if (content is null)
        {
            throw new InlineFileRefusedException($"files[{index}].content is missing");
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
                    throw new InlineFileRefusedException($"files[{index}].content is not valid base64");
                }

                break;
            default:
                throw new InlineFileRefusedException($"files[{index}].encoding is utf8 or base64");
        }

        return new InlineFile(path, bytes, executable);
    }

    /// <summary>Writes <paramref name="files"/> to <paramref name="output"/> as a plain tar and answers how many entries it holds.</summary>
    /// <exception cref="InlineFileRefusedException">A path is twice, both a file and a folder, or past <paramref name="maxEntries"/>.</exception>
    public static async Task<int> WriteTarAsync(IReadOnlyList<InlineFile> files, Stream output, int maxEntries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(output);
        var paths = new SourcePaths(maxEntries);
        var writer = new TarWriter(output, TarEntryFormat.Gnu, leaveOpen: true);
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
                throw new InlineFileRefusedException(e.Message);
            }
        }

        return paths.Count;
    }
}
