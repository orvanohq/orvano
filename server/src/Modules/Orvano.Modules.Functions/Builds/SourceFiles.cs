using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Builds;

/// <summary>
/// The folder uploaded sources wait in (spec 0055, AC-6): <c>&lt;SourcePath&gt;/projects/&lt;project id&gt;/&lt;build id&gt;.tar</c>
/// (files mode 600, folders 700) and <c>&lt;SourcePath&gt;/tmp/</c> for unpacking. Every path comes from typed IDs alone,
/// never from the archive.
/// </summary>
internal sealed class SourceFiles(IOptions<FunctionsOptions> options)
{
    public const string ProjectsFolder = "projects";

    public const string TempFolder = "tmp";

    private const UnixFileMode FolderMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public string Root => Path.GetFullPath(options.Value.SourcePath);

    public string Temp => Path.Combine(Root, TempFolder);

    public string ProjectFolder(ProjectId projectId) => Path.Combine(Root, ProjectsFolder, projectId.Value.ToString("N"));

    public string PathOf(ProjectId projectId, BuildId buildId) => Path.Combine(ProjectFolder(projectId), $"{buildId.Value:N}.tar");

    /// <summary>A new temporary file for an unpacked tar, mode 600; the caller moves or deletes it.</summary>
    public (string Path, FileStream Stream) CreateTemp()
    {
        CreateFolder(Temp);
        var path = Path.Combine(Temp, $"{Guid.NewGuid():N}.tar");
        var file = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows())
        {
            file.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return (path, new FileStream(path, file));
    }

    /// <summary>Moves a finished temporary tar to the build's place.</summary>
    public void Place(string tempPath, ProjectId projectId, BuildId buildId)
    {
        CreateFolder(ProjectFolder(projectId));
        File.Move(tempPath, PathOf(projectId, buildId));
    }

    public void Delete(ProjectId projectId, BuildId buildId) => TryDelete(PathOf(projectId, buildId));

    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The trim removes what is left.
        }
    }

    public void DeleteProject(ProjectId projectId)
    {
        var folder = ProjectFolder(projectId);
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
}

/// <summary>
/// The startup check of spec 0055 (configuration): creates <c>Functions:SourcePath</c> with its <c>projects</c> and
/// <c>tmp</c> folders (mode 700), writes and deletes a probe file, and stops the host naming the path when it cannot.
/// </summary>
internal sealed partial class SourcePathCheck(SourceFiles files, ILogger<SourcePathCheck> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var root = files.Root;
        try
        {
            SourceFiles.CreateFolder(root);
            SourceFiles.CreateFolder(Path.Combine(root, SourceFiles.ProjectsFolder));
            SourceFiles.CreateFolder(files.Temp);
            var probe = Path.Combine(files.Temp, $"probe-{Guid.NewGuid():N}");
            File.WriteAllBytes(probe, [1]);
            File.Delete(probe);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            LogUnwritable(logger, root, exception);
            throw new InvalidOperationException(
                $"The functions source folder {root} (the setting Functions:SourcePath) cannot be created or written: {exception.Message}", exception);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Critical, Message = "The functions source folder {Root} (Functions:SourcePath) cannot be created or written")]
    private static partial void LogUnwritable(ILogger logger, string root, Exception exception);
}
