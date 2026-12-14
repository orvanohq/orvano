using System.Buffers;
using System.Security.Cryptography;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Sites.Files;

/// <summary>
/// The site files on disk (spec 0076, AC-7): <c>&lt;RootPath&gt;/projects/&lt;project&gt;/sites/&lt;site&gt;/blobs/&lt;xx&gt;/&lt;sha256&gt;</c>,
/// from spec 0082 <c>.../sites/&lt;site&gt;/sources/&lt;deployment&gt;.tar</c> (a build's source until the build is final),
/// folders mode 700 and files mode 600, and <c>&lt;RootPath&gt;/tmp/</c> for files being written and archive scratch copies.
/// The only builder of these paths, and only from typed IDs and a checked lowercase hex digest: no path from a request or
/// an archive ever names a file here.
/// </summary>
internal sealed class SiteFiles(IOptions<SitesOptions> options)
{
    public const string ProjectsFolder = "projects";

    public const string TempFolder = "tmp";

    private const UnixFileMode FolderMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private const UnixFileMode FileMode600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public string Root => Path.GetFullPath(options.Value.RootPath);

    public string Temp => Path.Combine(Root, TempFolder);

    public string ProjectsRoot => Path.Combine(Root, ProjectsFolder);

    public string ProjectFolder(ProjectId projectId) => Path.Combine(ProjectsRoot, projectId.Value.ToString("N"));

    public string SitesFolder(ProjectId projectId) => Path.Combine(ProjectFolder(projectId), "sites");

    public string SiteFolder(ProjectId projectId, SiteId siteId) => Path.Combine(SitesFolder(projectId), siteId.Value.ToString("N"));

    public string BlobsFolder(ProjectId projectId, SiteId siteId) => Path.Combine(SiteFolder(projectId, siteId), "blobs");

    /// <summary>The folder of the site's stored build sources (spec 0082, AC-2).</summary>
    public string SourcesFolder(ProjectId projectId, SiteId siteId) => Path.Combine(SiteFolder(projectId, siteId), "sources");

    /// <summary>The stored source tar of one <c>nextjs</c> deployment, until its build is final.</summary>
    public string SourcePath(ProjectId projectId, SiteId siteId, SiteDeploymentId deploymentId) =>
        Path.Combine(SourcesFolder(projectId, siteId), deploymentId.Value.ToString("N") + ".tar");

    /// <summary>Moves a written temporary file into place as a deployment's source tar.</summary>
    public void PlaceSource(string tempPath, ProjectId projectId, SiteId siteId, SiteDeploymentId deploymentId)
    {
        var path = SourcePath(projectId, siteId, deploymentId);
        CreateFolder(Path.GetDirectoryName(path)!);
        File.Move(tempPath, path, overwrite: true);
    }

    /// <summary>Opens a deployment's source tar to read, or null when it is not on disk.</summary>
    public FileStream? OpenSource(ProjectId projectId, SiteId siteId, SiteDeploymentId deploymentId)
    {
        try
        {
            return new FileStream(SourcePath(projectId, siteId, deploymentId), new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.Read | FileShare.Delete,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            });
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public void DeleteSource(ProjectId projectId, SiteId siteId, SiteDeploymentId deploymentId) => TryDelete(SourcePath(projectId, siteId, deploymentId));

    /// <summary>The path of one blob; throws on anything but 32 bytes.</summary>
    public string BlobPath(ProjectId projectId, SiteId siteId, ReadOnlySpan<byte> sha256)
    {
        if (sha256.Length != SHA256.HashSizeInBytes)
        {
            throw new ArgumentException("A blob digest is 32 bytes.", nameof(sha256));
        }

        var hex = Convert.ToHexStringLower(sha256);
        return Path.Combine(BlobsFolder(projectId, siteId), hex[..2], hex);
    }

    /// <summary>A new private file under <c>tmp/</c> (mode 600) for a blob or a scratch copy; the caller places or deletes it.</summary>
    public (string Path, FileStream Stream) CreateTemp(string extension)
    {
        CreateFolder(Temp);
        var path = Path.Combine(Temp, $"{Guid.NewGuid():N}.{extension}");
        var file = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows())
        {
            file.UnixCreateMode = FileMode600;
        }

        return (path, new FileStream(path, file));
    }

    /// <summary>Moves a written temporary file into place as a blob, over any leftover file of the same digest.</summary>
    public void Place(string tempPath, ProjectId projectId, SiteId siteId, ReadOnlySpan<byte> sha256)
    {
        var path = BlobPath(projectId, siteId, sha256);
        CreateFolder(Path.GetDirectoryName(path)!);
        File.Move(tempPath, path, overwrite: true);
    }

    /// <summary>Opens a blob to read, or null when it is not on disk.</summary>
    public FileStream? OpenRead(ProjectId projectId, SiteId siteId, ReadOnlySpan<byte> sha256)
    {
        try
        {
            return new FileStream(BlobPath(projectId, siteId, sha256), new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.Read | FileShare.Delete,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            });
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public void DeleteBlob(ProjectId projectId, SiteId siteId, ReadOnlySpan<byte> sha256) => TryDelete(BlobPath(projectId, siteId, sha256));

    public void DeleteSite(ProjectId projectId, SiteId siteId) => DeleteFolder(SiteFolder(projectId, siteId));

    public void DeleteProject(ProjectId projectId) => DeleteFolder(ProjectFolder(projectId));

    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The sweep removes what is left.
        }
    }

    public static void DeleteFolder(string folder)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }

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

    /// <summary>Reads a stored blob's digest back from its file name, or null when the name is not one.</summary>
    public static byte[]? DigestOf(string fileName)
    {
        if (fileName.Length != 64 || fileName.AsSpan().ContainsAnyExcept(HexDigits))
        {
            return null;
        }

        return Convert.FromHexString(fileName);
    }

    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789abcdef");
}

/// <summary>
/// Makes <c>Sites:RootPath</c> with <c>projects/</c> and <c>tmp/</c> at startup and stops the host when a probe file cannot
/// be written there (spec 0076, "Configuration required").
/// </summary>
internal sealed partial class SiteRootCheck(SiteFiles files, ILogger<SiteRootCheck> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var root = files.Root;
        try
        {
            SiteFiles.CreateFolder(root);
            SiteFiles.CreateFolder(files.ProjectsRoot);
            SiteFiles.CreateFolder(files.Temp);
            var probe = Path.Combine(files.Temp, $"probe-{Guid.NewGuid():N}");
            File.WriteAllBytes(probe, [1]);
            File.Delete(probe);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            LogUnwritable(logger, root, exception);
            throw new InvalidOperationException(
                $"The sites folder {root} (the setting Sites:RootPath) cannot be created or written: {exception.Message}", exception);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Critical, Message = "The sites folder {Root} cannot be created or written")]
    private static partial void LogUnwritable(ILogger logger, string root, Exception exception);
}
