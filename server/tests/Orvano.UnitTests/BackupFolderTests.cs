using Orvano.Infrastructure.Database;
using Orvano.Modules.Backups;

namespace Orvano.UnitTests;

/// <summary>The startup's probe of the backup folder (spec 0092, AC-4): what it tries and what it tells the operator to fix.</summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class BackupFolderTests
{
    private const UnixFileMode ReadOnly = UnixFileMode.UserRead | UnixFileMode.UserExecute;

    private const UnixFileMode Writable = ReadOnly | UnixFileMode.UserWrite;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("local")]
    [InlineData("s3")]
    public async Task A_work_folder_that_cannot_be_written_names_the_folder_to_fix(string target)
    {
        var root = Directory.CreateTempSubdirectory("orvano-backup-folder-").FullName;
        try
        {
            File.SetUnixFileMode(root, ReadOnly);

            var refused = await Assert.ThrowsAsync<DatabaseStartupException>(() => BackupsStartup.RunAsync(Options(root, target), Cancel));

            Assert.EndsWith($"sudo chown 1654:1654 {root}", refused.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("s3://", refused.Message, StringComparison.Ordinal);
        }
        finally
        {
            Delete(root);
        }
    }

    // A backup makes its folder beside tmp/, so a writable tmp/ alone is not enough; with S3 only tmp/ is used.
    [Theory]
    [InlineData("local", false)]
    [InlineData("s3", true)]
    public async Task A_writable_work_folder_in_a_read_only_one_is_enough_only_for_s3(string target, bool starts)
    {
        var root = Directory.CreateTempSubdirectory("orvano-backup-folder-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "tmp"));
            File.SetUnixFileMode(root, ReadOnly);

            var started = await Record.ExceptionAsync(() => BackupsStartup.RunAsync(Options(root, target), Cancel));

            Assert.Equal(starts, started is null);
        }
        finally
        {
            Delete(root);
        }
    }

    private static BackupsOptions Options(string root, string target) =>
        new() { Target = target, LocalPath = root, S3 = new BackupS3Options { Bucket = "backups", Prefix = "orvano/" } };

    private static void Delete(string root)
    {
        File.SetUnixFileMode(root, Writable);
        Directory.Delete(root, recursive: true);
    }
}
