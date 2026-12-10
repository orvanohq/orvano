using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Orvano.Modules.Storage.Blobs;

/// <summary>
/// The blob store on local disk (spec 0041): blobs under <c>&lt;RootPath&gt;/projects/</c>, staged writes under
/// <c>&lt;RootPath&gt;/tmp/</c>. Every path is built from a <see cref="BlobKey"/> or a staged handle, checked against
/// its grammar, and checked again to resolve inside <c>RootPath</c>. Folders are mode 700 and files 600 on Unix.
/// </summary>
internal sealed partial class LocalBlobStore(IOptions<StorageOptions> options) : IBlobStore
{
    private const int BufferSize = 81_920;

    public const string ProjectsFolder = "projects";

    public const string TempFolder = "tmp";

    public static readonly UnixFileMode FolderMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public static readonly UnixFileMode FileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    [GeneratedRegex("^[0-9a-f]{32}\\.part$", RegexOptions.CultureInvariant)]
    private static partial Regex HandleGrammar();

    private string Root { get; } = Path.GetFullPath(options.Value.RootPath);

    public async Task<StagedBlob> StageAsync(Stream source, long limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        var handle = Guid.NewGuid().ToString("N") + ".part";
        var path = TempPath(handle);
        var completed = false;
        try
        {
            FileStream file;
            try
            {
                file = Create(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new BlobStoreUnavailableException("The storage folder cannot be written.", exception);
            }

            long size = 0;
            var head = new byte[MimeSnifferLength];
            var headLength = 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (file.ConfigureAwait(false))
            {
                var buffer = new byte[BufferSize];
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    size += read;
                    if (size > limit)
                    {
                        throw new BlobTooLargeException(limit);
                    }

                    if (headLength < head.Length)
                    {
                        var take = Math.Min(read, head.Length - headLength);
                        buffer.AsSpan(0, take).CopyTo(head.AsSpan(headLength));
                        headLength += take;
                    }

                    hash.AppendData(buffer, 0, read);
                    try
                    {
                        await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    }
                    catch (IOException exception)
                    {
                        throw new BlobStoreUnavailableException("The storage folder cannot be written (is the disk full?).", exception);
                    }
                }

                try
                {
                    await file.FlushAsync(cancellationToken).ConfigureAwait(false);
                    file.Flush(flushToDisk: true);
                }
                catch (IOException exception)
                {
                    throw new BlobStoreUnavailableException("The storage folder cannot be written (is the disk full?).", exception);
                }
            }

            completed = true;
            return new StagedBlob(handle, size, hash.GetHashAndReset(), head[..headLength]);
        }
        finally
        {
            if (!completed)
            {
                TryDelete(path);
            }
        }
    }

    public Task CommitAsync(StagedBlob staged, BlobKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(staged);
        var source = TempPath(staged.Handle);
        var target = KeyPath(key);
        try
        {
            CreateFolder(Path.GetDirectoryName(target)!);
            File.Move(source, target, overwrite: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new BlobStoreUnavailableException("The storage folder cannot be written.", exception);
        }

        return Task.CompletedTask;
    }

    public Task DiscardAsync(StagedBlob staged)
    {
        ArgumentNullException.ThrowIfNull(staged);
        TryDelete(TempPath(staged.Handle));
        return Task.CompletedTask;
    }

    public Task<Stream?> OpenReadAsync(BlobKey key, CancellationToken cancellationToken)
    {
        var path = KeyPath(key);
        try
        {
            Stream stream = new FileStream(path, new FileStreamOptions
            {
                Mode = System.IO.FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.Read | FileShare.Delete,
                BufferSize = 0,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            });
            return Task.FromResult<Stream?>(stream);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return Task.FromResult<Stream?>(null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new BlobStoreUnavailableException("The storage folder cannot be read.", exception);
        }
    }

    public Task DeleteAsync(BlobKey key, CancellationToken cancellationToken)
    {
        var path = KeyPath(key);
        try
        {
            File.Delete(path);
        }
        catch (DirectoryNotFoundException)
        {
            // Already gone with its folder.
        }

        return Task.CompletedTask;
    }

    public Task DeletePrefixAsync(BucketPrefix prefix, CancellationToken cancellationToken)
    {
        var path = PrefixPath(prefix);
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
            // Already gone.
        }

        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<BucketPrefix> ListProjectsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var folder = Path.Combine(Root, ProjectsFolder);
        if (!Directory.Exists(folder))
        {
            yield break;
        }

        foreach (var directory in Directory.EnumerateDirectories(folder))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var prefix = $"{ProjectsFolder}/{Path.GetFileName(directory)}";
            if (BucketPrefix.IsWellFormed(prefix) && !prefix.Contains("/bkt_", StringComparison.Ordinal))
            {
                yield return new BucketPrefix(prefix);
            }
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    public async IAsyncEnumerable<(BlobKey Key, DateTimeOffset WrittenAt)> ListAsync(BucketPrefix project, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var folder = PrefixPath(project);
        if (!Directory.Exists(folder))
        {
            yield break;
        }

        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(Root, file).Replace(Path.DirectorySeparatorChar, '/');
            if (BlobKey.TryParse(relative, out var key))
            {
                yield return (key.Value, new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero));
            }
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    public Task<int> DeleteStaleStagedAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var folder = Path.Combine(Root, TempFolder);
        var removed = 0;
        if (!Directory.Exists(folder))
        {
            return Task.FromResult(0);
        }

        foreach (var file in Directory.EnumerateFiles(folder))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.GetLastWriteTimeUtc(file) < cutoff.UtcDateTime && TryDelete(file))
            {
                removed++;
            }
        }

        return Task.FromResult(removed);
    }

    /// <summary>The full path of a key, after its grammar and the root check.</summary>
    public string KeyPath(BlobKey key)
    {
        var relative = key.Path;
        if (!BlobKey.IsWellFormed(relative))
        {
            throw new InvalidOperationException($"The blob key '{relative}' does not match the key grammar.");
        }

        return Inside(relative);
    }

    private string PrefixPath(BucketPrefix prefix)
    {
        if (!BucketPrefix.IsWellFormed(prefix.Path))
        {
            throw new InvalidOperationException($"The blob prefix '{prefix.Path}' does not match the prefix grammar.");
        }

        return Inside(prefix.Path);
    }

    private string TempPath(string handle)
    {
        if (!HandleGrammar().IsMatch(handle))
        {
            throw new InvalidOperationException("A staged blob handle does not match its grammar.");
        }

        return Inside($"{TempFolder}/{handle}");
    }

    private string Inside(string relative)
    {
        var full = Path.GetFullPath(Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar)));
        var root = Root.EndsWith(Path.DirectorySeparatorChar) ? Root : Root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("A blob path resolved outside Storage:RootPath.");
        }

        return full;
    }

    private const int MimeSnifferLength = 512;

    private static FileStream Create(string path)
    {
        var options = new FileStreamOptions
        {
            Mode = System.IO.FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = 0,
            Options = FileOptions.Asynchronous,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = FileMode;
        }

        return new FileStream(path, options);
    }

    /// <summary>Creates a folder (and its parents) with mode 700 on Unix.</summary>
    public static void CreateFolder(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, FolderMode);
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
