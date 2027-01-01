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

    [GeneratedRegex("^[0-9a-f]{32}\\.part\\z", RegexOptions.CultureInvariant)]
    private static partial Regex HandleGrammar();

    private string Root { get; } = Path.GetFullPath(options.Value.RootPath);

    public string Location => $"the folder {Root} (Storage:RootPath)";

    public bool KeepsMarker => false;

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

    public Task<bool> ExistsAsync(BlobKey key, CancellationToken cancellationToken) => Task.FromResult(File.Exists(KeyPath(key)));

    // StorageRootCheck already proves the folder can be written.
    public Task ProbeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    // A disk folder is not shared by mistake the way a bucket is (spec 0047, AC-9): no marker.
    public Task<string?> ReadMarkerAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);

    public Task<bool> TryWriteMarkerAsync(string text, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The local blob store keeps no store marker.");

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

    public async Task<AppendResult> AppendAsync(UploadKey key, long fromOffset, Stream source, long maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(fromOffset);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        var path = UploadPath(key);
        FileStream? file;
        try
        {
            file = OpenPartial(path, create: fromOffset == 0);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new BlobStoreUnavailableException("The storage folder cannot be written.", exception);
        }

        if (file is null)
        {
            return new AppendResult(0, AppendEnd.Missing);
        }

        await using (file.ConfigureAwait(false))
        {
            if (file.Length < fromOffset)
            {
                return new AppendResult(0, AppendEnd.Missing);
            }

            long written = 0;
            var end = AppendEnd.Completed;
            try
            {
                file.SetLength(fromOffset);
                file.Position = fromOffset;
                var buffer = new byte[BufferSize];
                while (true)
                {
                    int read;
                    try
                    {
                        read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (IsEarlyEnd(exception))
                    {
                        // Spec 0045, AC-12: the client went away or the request was aborted; keep what arrived.
                        end = AppendEnd.Interrupted;
                        break;
                    }

                    if (read == 0)
                    {
                        break;
                    }

                    var take = (int)Math.Min(read, maxBytes - written);
                    if (take < read)
                    {
                        end = AppendEnd.OverLimit;
                        break;
                    }

                    await file.WriteAsync(buffer.AsMemory(0, read), CancellationToken.None).ConfigureAwait(false);
                    written += read;
                }

                if (end == AppendEnd.OverLimit)
                {
                    written = 0;
                    file.SetLength(fromOffset);
                }

                await file.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }
            catch (IOException exception)
            {
                TryCut(file, fromOffset);
                throw new BlobStoreUnavailableException("The storage folder cannot be written (is the disk full?).", exception);
            }

            return new AppendResult(written, end);
        }
    }

    public async Task<byte[]> ReadHeadAsync(UploadKey key, int count, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        var path = UploadPath(key);
        try
        {
            var stream = new FileStream(path, new FileStreamOptions
            {
                Mode = System.IO.FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.ReadWrite | FileShare.Delete,
                BufferSize = 0,
                Options = FileOptions.Asynchronous,
            });
            await using (stream.ConfigureAwait(false))
            {
                var head = new byte[count];
                var length = 0;
                int read;
                while (length < count && (read = await stream.ReadAsync(head.AsMemory(length), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    length += read;
                }

                return head[..length];
            }
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new BlobStoreUnavailableException("The storage folder cannot be read.", exception);
        }
    }

    public async Task<BlobDigest?> HashAsync(UploadKey key, CancellationToken cancellationToken)
    {
        var path = UploadPath(key);
        FileStream stream;
        try
        {
            stream = new FileStream(path, new FileStreamOptions
            {
                Mode = System.IO.FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.Read | FileShare.Delete,
                BufferSize = 0,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            });
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new BlobStoreUnavailableException("The storage folder cannot be read.", exception);
        }

        await using (stream.ConfigureAwait(false))
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var head = new byte[MimeSnifferLength];
            var headLength = 0;
            long size = 0;
            var buffer = new byte[1024 * 1024];
            int read;
            try
            {
                while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    if (headLength < head.Length)
                    {
                        var take = Math.Min(read, head.Length - headLength);
                        buffer.AsSpan(0, take).CopyTo(head.AsSpan(headLength));
                        headLength += take;
                    }

                    hash.AppendData(buffer, 0, read);
                    size += read;
                }
            }
            catch (IOException exception)
            {
                throw new BlobStoreUnavailableException("The storage folder cannot be read.", exception);
            }

            return new BlobDigest(size, hash.GetHashAndReset(), head[..headLength]);
        }
    }

    public Task CommitUploadAsync(UploadKey upload, BlobKey file, BlobDigest digest, CancellationToken cancellationToken) =>
        Move(UploadPath(upload), KeyPath(file));

    public Task UncommitUploadAsync(BlobKey file, UploadKey upload, CancellationToken cancellationToken) =>
        Move(KeyPath(file), UploadPath(upload));

    public Task DeleteUploadAsync(UploadKey key, CancellationToken cancellationToken)
    {
        var path = UploadPath(key);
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

    public async IAsyncEnumerable<(UploadKey Key, DateTimeOffset WrittenAt)> ListUploadsAsync(BucketPrefix project, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var folder = PrefixPath(project);
        if (!Directory.Exists(folder))
        {
            yield break;
        }

        foreach (var bucket in Directory.EnumerateDirectories(folder))
        {
            var uploads = Path.Combine(bucket, UploadKey.Folder);
            if (!Directory.Exists(uploads))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(uploads))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(Root, file).Replace(Path.DirectorySeparatorChar, '/');
                if (UploadKey.TryParse(relative, out var key))
                {
                    yield return (key.Value, new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero));
                }
            }
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>The full path of an upload's partial blob, after its grammar and the root check.</summary>
    public string UploadPath(UploadKey key)
    {
        var relative = key.Path;
        if (!UploadKey.IsWellFormed(relative))
        {
            throw new InvalidOperationException($"The upload key '{relative}' does not match the key grammar.");
        }

        return Inside(relative);
    }

    // The client went away, Kestrel cut a slow sender, or the request (or the lease) was cancelled.
    private static bool IsEarlyEnd(Exception exception) =>
        exception is OperationCanceledException or IOException or Microsoft.AspNetCore.Http.BadHttpRequestException
            or Microsoft.AspNetCore.Connections.ConnectionResetException;

    // A partial blob opened for writing by one writer alone; null when it is missing and may not be created.
    private static FileStream? OpenPartial(string path, bool create)
    {
        var options = new FileStreamOptions
        {
            Mode = create ? System.IO.FileMode.OpenOrCreate : System.IO.FileMode.Open,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            BufferSize = 0,
            Options = FileOptions.Asynchronous,
        };
        if (create && !OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = FileMode;
        }

        try
        {
            if (create)
            {
                CreateFolder(Path.GetDirectoryName(path)!);
            }

            return new FileStream(path, options);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static void TryCut(FileStream file, long length)
    {
        try
        {
            file.SetLength(length);
        }
        catch (IOException)
        {
            // The next append cuts it again from the stored offset.
        }
    }

    private static Task Move(string source, string target)
    {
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

    /// <summary>The full path of a staged blob, after its grammar and the root check (the S3 store sends it from here).</summary>
    public string StagedPath(StagedBlob staged)
    {
        ArgumentNullException.ThrowIfNull(staged);
        return TempPath(staged.Handle);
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
