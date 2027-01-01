using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Modules.Storage.Blobs;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.Transforms;

/// <summary>
/// The transform cache on local disk (spec 0049, AC-9 to AC-11), on both backends: results under
/// <c>&lt;CachePath&gt;/projects/&lt;prj&gt;/&lt;bkt&gt;/&lt;xx&gt;/&lt;blob&gt;/&lt;key&gt;.&lt;ext&gt;</c> (the <see cref="BlobKey"/> layout),
/// written to <c>tmp/</c> first and renamed into place, never overwritten. An in memory index (size and last use) built by
/// a startup scan keeps the total under <c>CacheMaxBytes</c> with a least recently used trim. Every path is built from a
/// <see cref="BlobKey"/> and a hash, checked, and checked again to resolve inside the cache folder. Nothing here ever
/// fails a request: an I/O problem turns caching off for that result (or, at startup, until the next start).
/// </summary>
internal sealed partial class TransformCache
{
    public const string TempFolder = "tmp";

    /// <summary>How many recent keys the admission set remembers (AC-10).</summary>
    public const int MaxSeenKeys = 100_000;

    private static readonly TimeSpan SeenWindow = TimeSpan.FromHours(1);

    private static readonly TimeSpan TouchAge = TimeSpan.FromHours(1);

    private readonly TimeProvider _time;
    private readonly ILogger<TransformCache> _logger;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _index = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _seen = new(StringComparer.Ordinal);
    private long _total;
    private Task _trim = Task.CompletedTask;
    private volatile bool _ready;
    private volatile bool _broken;

    public TransformCache(IOptions<StorageOptions> options, TimeProvider time, ILogger<TransformCache> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        var settings = options.Value;
        Root = settings.TransformCachePath;
        MaxBytes = settings.Transforms.CacheMaxBytes;
        MinFreeBytes = settings.Transforms.CacheMinFreeBytes;
        _time = time;
        _logger = logger;
    }

    private sealed class Entry(long size, DateTimeOffset lastUse)
    {
        public long Size { get; } = size;

        public DateTimeOffset LastUse { get; set; } = lastUse;
    }

    /// <summary>The cache folder (full path).</summary>
    public string Root { get; }

    public long MaxBytes { get; }

    public long MinFreeBytes { get; }

    /// <summary>Whether results may be kept (a cap above 0 and a folder that works).</summary>
    public bool Enabled => MaxBytes > 0 && !_broken;

    /// <summary>Whether the startup scan has ended.</summary>
    public bool Ready => _ready;

    /// <summary>The bytes the index counts.</summary>
    public long TotalBytes
    {
        get
        {
            lock (_lock)
            {
                return _total;
            }
        }
    }

    /// <summary>The running (or last) trim, for tests.</summary>
    internal Task TrimTask
    {
        get
        {
            lock (_lock)
            {
                return _trim;
            }
        }
    }

    [GeneratedRegex("^[0-9a-f]{64}\\.(jpg|png|webp)\\z", RegexOptions.CultureInvariant)]
    private static partial Regex ResultName();

    /// <summary>The full path of one result.</summary>
    public string PathOf(BlobKey blob, TransformPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var name = plan.Key + plan.Extension;
        if (!BlobKey.IsWellFormed(blob.Path) || !ResultName().IsMatch(name))
        {
            throw new InvalidOperationException("A transform cache path is not well formed.");
        }

        return Inside($"{blob.Path}/{name}");
    }

    /// <summary>
    /// Makes the folders, deletes every temporary file (one process owns the folder) and counts the results already there.
    /// A folder that cannot be made or written turns caching off until the next start.
    /// </summary>
    public void Start()
    {
        try
        {
            LocalBlobStore.CreateFolder(Root);
            var temp = Inside(TempFolder);
            LocalBlobStore.CreateFolder(temp);
            foreach (var file in Directory.EnumerateFiles(temp))
            {
                TryDelete(file);
            }

            var probe = Path.Combine(temp, $"probe-{Guid.NewGuid():N}.part");
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _broken = true;
            LogBroken(_logger, Root, exception);
            return;
        }

        var projects = Path.Combine(Root, "projects");
        if (Directory.Exists(projects))
        {
            foreach (var file in Directory.EnumerateFiles(projects, "*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 5, IgnoreInaccessible = true }))
            {
                var relative = Path.GetRelativePath(Root, file).Replace(Path.DirectorySeparatorChar, '/');
                var slash = relative.LastIndexOf('/');
                if (slash < 0 || !BlobKey.IsWellFormed(relative[..slash]) || !ResultName().IsMatch(relative[(slash + 1)..]))
                {
                    continue;
                }

                try
                {
                    var info = new FileInfo(file);
                    lock (_lock)
                    {
                        if (_index.TryAdd(relative, new Entry(info.Length, info.LastWriteTimeUtc)))
                        {
                            _total += info.Length;
                        }
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // Gone or unreadable: not counted, and a hit on it is a miss.
                }
            }
        }

        _ready = true;
        TrimIfOver();
    }

    /// <summary>Opens a cached result for reading, or <see langword="null"/> on a miss (a vanished or unreadable file is a miss).</summary>
    public FileStream? TryOpen(string path)
    {
        if (MaxBytes <= 0)
        {
            return null;
        }

        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 0, FileOptions.Asynchronous);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Forget(path);
            return null;
        }

        var now = _time.GetUtcNow();
        var relative = Relative(path);
        var touch = false;
        lock (_lock)
        {
            if (_index.TryGetValue(relative, out var entry))
            {
                touch = now - entry.LastUse > TouchAge;
                entry.LastUse = now;
            }
            else
            {
                // A result the scan has not reached yet, or one written before a restart: count it now.
                _index[relative] = new Entry(stream.Length, now);
                _total += stream.Length;
            }
        }

        if (touch)
        {
            try
            {
                File.SetLastWriteTimeUtc(path, now.UtcDateTime);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Order after a restart is a nicety; the hit is what matters.
            }
        }

        return stream;
    }

    /// <summary>
    /// Whether a miss may be kept (AC-10): always for a caller with a credential; for one with none only when the same
    /// key was asked for in the last hour.
    /// </summary>
    public bool ShouldAdmit(string path, bool credentialed)
    {
        if (credentialed)
        {
            return true;
        }

        var now = _time.GetUtcNow();
        lock (_lock)
        {
            if (_seen.TryGetValue(path, out var at) && now - at < SeenWindow)
            {
                _seen.Remove(path);
                return true;
            }

            if (_seen.Count >= MaxSeenKeys)
            {
                foreach (var (key, seenAt) in _seen.ToList())
                {
                    if (now - seenAt >= SeenWindow)
                    {
                        _seen.Remove(key);
                    }
                }

                if (_seen.Count >= MaxSeenKeys)
                {
                    _seen.Clear();
                }
            }

            _seen[path] = now;
            return false;
        }
    }

    /// <summary>
    /// Creates a temporary result file (mode 600 on Unix) under the cache's <c>tmp/</c>, or, when the cache folder cannot be
    /// used, under <see cref="FallbackFolder"/>, so a broken cache never fails a request (AC-10).
    /// </summary>
    public FileStream CreateTemp(out string path)
    {
        if (!_broken)
        {
            try
            {
                return CreateIn(Inside(TempFolder), out path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                LogWriteFailed(_logger, exception);
            }
        }

        return CreateIn(FallbackFolder, out path);
    }

    /// <summary>Where temporary results go when the cache folder cannot be written: a private folder in the system's temporary folder.</summary>
    public static string FallbackFolder { get; } = Path.Combine(Path.GetTempPath(), "orvano-transforms");

    private static FileStream CreateIn(string folder, out string path)
    {
        LocalBlobStore.CreateFolder(folder);
        path = Path.Combine(folder, $"{Guid.NewGuid():N}.part");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = LocalBlobStore.FileMode;
        }

        return new FileStream(path, options);
    }

    /// <summary>
    /// Moves a finished temporary result into the cache when it may be kept, and answers the path to serve: the cached
    /// file, or <see langword="null"/> to serve (and later delete) the temporary one.
    /// </summary>
    public string? Admit(string temp, string path, long size, bool admitted)
    {
        if (!Enabled || !admitted || size > MaxBytes / 8 || LowOnSpace())
        {
            return null;
        }

        try
        {
            LocalBlobStore.CreateFolder(Path.GetDirectoryName(path)!);
            File.Move(temp, path, overwrite: false);
        }
        catch (IOException) when (File.Exists(path))
        {
            // Made at the same time by another request: keep the one already there.
            TryDelete(temp);
            return path;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogWriteFailed(_logger, exception);
            return null;
        }

        var relative = Relative(path);
        lock (_lock)
        {
            if (_index.Remove(relative, out var old))
            {
                _total -= old.Size;
            }

            _index[relative] = new Entry(size, _time.GetUtcNow());
            _total += size;
        }

        TrimIfOver();
        return path;
    }

    /// <summary>Deletes one blob's results (a file delete or replace, AC-11). Never throws.</summary>
    public void DeleteBlob(BlobKey blob) => DeleteFolder(blob.Path);

    /// <summary>Deletes a bucket's or a project's results (AC-11). Never throws.</summary>
    public void DeletePrefix(BucketPrefix prefix) => DeleteFolder(prefix.Path);

    /// <summary>The project folders in the cache (for the sweep).</summary>
    public IEnumerable<ProjectId> ListProjects()
    {
        var projects = Path.Combine(Root, "projects");
        if (!Directory.Exists(projects))
        {
            yield break;
        }

        foreach (var folder in Directory.EnumerateDirectories(projects))
        {
            var name = Path.GetFileName(folder);
            if (BucketPrefix.IsWellFormed($"projects/{name}") && ProjectId.TryParse(name, null, out var project))
            {
                yield return project;
            }
        }
    }

    /// <summary>The blob folders under a project, with when each was last written (for the sweep).</summary>
    public IEnumerable<(BlobKey Key, DateTimeOffset WrittenAt)> ListBlobs(ProjectId project)
    {
        var folder = Inside(BucketPrefix.Of(project).Path);
        if (!Directory.Exists(folder))
        {
            yield break;
        }

        foreach (var blob in Directory.EnumerateDirectories(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true }))
        {
            var relative = Path.GetRelativePath(Root, blob).Replace(Path.DirectorySeparatorChar, '/');
            if (BlobKey.TryParse(relative, out var key))
            {
                yield return (key.Value, Directory.GetLastWriteTimeUtc(blob));
            }
        }
    }

    /// <summary>Deletes temporary files older than <paramref name="cutoff"/> and answers how many.</summary>
    public int DeleteStaleTemp(DateTimeOffset cutoff)
    {
        var folder = Inside(TempFolder);
        if (!Directory.Exists(folder))
        {
            return 0;
        }

        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(folder))
        {
            if (File.GetLastWriteTimeUtc(file) < cutoff.UtcDateTime && TryDelete(file))
            {
                removed++;
            }
        }

        return removed;
    }

    /// <summary>Deletes a temporary result. Never throws.</summary>
    public static bool TryDelete(string path)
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

    private void DeleteFolder(string relative)
    {
        var folder = Inside(relative);
        lock (_lock)
        {
            var prefix = relative + "/";
            foreach (var key in _index.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            {
                _total -= _index[key].Size;
                _index.Remove(key);
            }
        }

        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogDeleteFailed(_logger, relative, exception);
        }
    }

    private void Forget(string path)
    {
        var relative = Relative(path);
        lock (_lock)
        {
            if (_index.Remove(relative, out var entry))
            {
                _total -= entry.Size;
            }
        }
    }

    private void TrimIfOver()
    {
        lock (_lock)
        {
            if (!_ready || _total <= MaxBytes || !_trim.IsCompleted)
            {
                return;
            }

            _trim = Task.Run(Trim);
        }
    }

    // AC-10: one trim at a time; the least recently used go until the total is at most 90% of the cap.
    private void Trim()
    {
        List<string> victims = [];
        lock (_lock)
        {
            var target = MaxBytes / 10 * 9;
            foreach (var (key, entry) in _index.OrderBy(pair => pair.Value.LastUse).ToList())
            {
                if (_total <= target)
                {
                    break;
                }

                _index.Remove(key);
                _total -= entry.Size;
                victims.Add(key);
            }
        }

        foreach (var victim in victims)
        {
            TryDelete(Inside(victim));
        }
    }

    private bool LowOnSpace()
    {
        if (MinFreeBytes <= 0)
        {
            return false;
        }

        try
        {
            return new DriveInfo(Root).AvailableFreeSpace < MinFreeBytes;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private string Relative(string path) => Path.GetRelativePath(Root, path).Replace(Path.DirectorySeparatorChar, '/');

    private string Inside(string relative)
    {
        var full = Path.GetFullPath(Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar)));
        var root = Root.EndsWith(Path.DirectorySeparatorChar) ? Root : Root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("A transform cache path resolved outside the cache folder.");
        }

        return full;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The image transform cache folder {Folder} cannot be used; transforms run without a cache until the next start")]
    private static partial void LogBroken(ILogger logger, string folder, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "An image transform result could not be kept in the cache; it is served once")]
    private static partial void LogWriteFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not delete the transform cache folder {Folder}; the sweep retries")]
    private static partial void LogDeleteFailed(ILogger logger, string folder, Exception exception);
}
