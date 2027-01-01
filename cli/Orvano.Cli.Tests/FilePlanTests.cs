using System.Runtime.Versioning;
using System.Text;
using Orvano.Cli.Commands.Init;
using Orvano.Cli.Core;

namespace Orvano.Cli.Tests;

/// <summary>
/// The write rules every <c>orvano init</c> file follows (spec 0079, AC-20): paths stay in the folder and never pass
/// through a link, a create never replaces a file that appeared meanwhile, an update checks the planned bytes, a replace
/// keeps the file's mode and replaces a link rather than following it, and a refused write leaves no temporary file.
/// </summary>
public sealed class FilePlanTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "orvano-file-plan", Guid.NewGuid().ToString("N"));
    private readonly string _outside = Path.Combine(Path.GetTempPath(), "orvano-file-plan", Guid.NewGuid().ToString("N"));

    public FilePlanTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
    }

    public void Dispose()
    {
        foreach (var folder in new[] { _root, _outside })
        {
            if (!OperatingSystem.IsWindows())
            {
                foreach (var path in Directory.EnumerateDirectories(folder, "*", SearchOption.AllDirectories).Prepend(folder))
                {
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            }

            Directory.Delete(folder, recursive: true);
        }
    }

    private string Full(string relative) => Path.Combine(_root, relative);

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    private static PlannedFile Planned(string path, FileAction action, string content, string? before = null) =>
        new(path, action, Bytes(content)) { Before = before is null ? null : Bytes(before) };

    private string[] TemporaryFiles() =>
        [.. Directory.EnumerateFiles(_root, "*.tmp", SearchOption.AllDirectories)];

    [Fact]
    public void A_create_writes_the_file_and_its_folders()
    {
        FilePlan.Write(_root, Planned("app/sign-in/page.tsx", FileAction.Create, "page"));

        Assert.Equal("page", File.ReadAllText(Full("app/sign-in/page.tsx")));
        Assert.Empty(TemporaryFiles());
    }

    // covers: AC-20 (a create moves without overwrite)
    [Fact]
    public void A_create_never_replaces_a_file_that_appeared_meanwhile()
    {
        var planned = Planned("package.json", FileAction.Create, "ours");
        File.WriteAllText(Full("package.json"), "theirs");

        var error = Assert.Throws<CliException>(() => FilePlan.Write(_root, planned));

        Assert.Equal("cli.file_exists", error.Code);
        Assert.Equal(ExitCodes.Conflict, error.ExitCode);
        Assert.Equal("package.json changed while init ran.", error.Detail);
        Assert.Equal("theirs", File.ReadAllText(Full("package.json")));
        Assert.Empty(TemporaryFiles());
    }

    // covers: AC-20 (an update first checks the target still has the bytes read when planning)
    [Fact]
    public void An_update_stops_when_the_file_changed_since_the_plan()
    {
        File.WriteAllText(Full(".gitignore"), "node_modules\nedited\n");
        var planned = Planned(".gitignore", FileAction.Update, "node_modules\n.env*.local\n", before: "node_modules\n");

        var error = Assert.Throws<CliException>(() => FilePlan.Write(_root, planned));

        Assert.Equal("cli.file_exists", error.Code);
        Assert.Equal(ExitCodes.Conflict, error.ExitCode);
        Assert.Equal("node_modules\nedited\n", File.ReadAllText(Full(".gitignore")));
    }

    [Fact]
    public void An_update_stops_when_the_file_was_deleted_since_the_plan()
    {
        var planned = Planned("AGENTS.md", FileAction.Update, "new", before: "old");

        var error = Assert.Throws<CliException>(() => FilePlan.Write(_root, planned));

        Assert.Equal("cli.file_exists", error.Code);
        Assert.False(File.Exists(Full("AGENTS.md")));
    }

    // covers: AC-20 (an update or replace keeps the old file's Unix mode)
    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void A_replace_keeps_the_file_mode()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes only.");
        File.WriteAllText(Full("README.md"), "old");
        const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        File.SetUnixFileMode(Full("README.md"), Private);

        FilePlan.Write(_root, Planned("README.md", FileAction.Replace, "new", before: "old"));

        Assert.Equal("new", File.ReadAllText(Full("README.md")));
        Assert.Equal(Private, File.GetUnixFileMode(Full("README.md")));
    }

    // covers: AC-20 (the temporary file is never open to more people than the file it replaces)
    [Theory]
    [UnsupportedOSPlatform("windows")]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite)]
    [InlineData(UnixFileMode.UserRead)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead)]
    public void The_temporary_file_of_a_replace_starts_no_wider_than_the_file(UnixFileMode kept)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes only.");

        using (var stream = FilePlan.CreateTemporary(Full("settings.tmp"), kept))
        {
            stream.Write("new"u8);
        }

        Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(Full("settings.tmp")) & ~(kept & (UnixFileMode.UserRead | UnixFileMode.UserWrite)));
    }

    // covers: AC-20 (no file is made executable)
    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void A_created_file_is_never_executable()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes only.");

        FilePlan.Write(_root, Planned("bin/main.dart", FileAction.Create, "void main() {}"));

        var mode = File.GetUnixFileMode(Full("bin/main.dart"));
        Assert.Equal(UnixFileMode.None, mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute));
    }

    // covers: AC-20 (a replaced link is replaced, never followed)
    [Fact]
    public void Replacing_a_link_replaces_the_link_and_leaves_its_target_alone()
    {
        var target = Path.Combine(_outside, "secret.txt");
        File.WriteAllText(target, "outside");
        File.CreateSymbolicLink(Full("next.config.ts"), target);

        FilePlan.Write(_root, Planned("next.config.ts", FileAction.Replace, "ours"));

        Assert.Null(new FileInfo(Full("next.config.ts")).LinkTarget);
        Assert.Equal("ours", File.ReadAllText(Full("next.config.ts")));
        Assert.Equal("outside", File.ReadAllText(target));
    }

    // covers: AC-20 (a link among the folders stops the run before any write)
    [Fact]
    public void A_write_under_a_folder_that_is_a_link_is_refused()
    {
        Directory.CreateSymbolicLink(Full("app"), _outside);

        var error = Assert.Throws<CliException>(() => FilePlan.Write(_root, Planned("app/page.tsx", FileAction.Create, "page")));

        Assert.Equal("cli.unsafe_path", error.Code);
        Assert.Equal(ExitCodes.Invalid, error.ExitCode);
        Assert.StartsWith("app is a link", error.Detail, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_outside));
    }

    [Fact]
    public void A_dangling_link_among_the_folders_is_refused_too()
    {
        Directory.CreateSymbolicLink(Full("lib"), Path.Combine(_outside, "missing"));

        var error = Assert.Throws<CliException>(() => FilePlan.CheckFolders(_root, "lib/orvano_options.dart"));

        Assert.Equal("cli.unsafe_path", error.Code);
    }

    [Fact]
    public void The_root_itself_may_be_a_link()
    {
        var link = Path.Combine(_outside, "root-link");
        Directory.CreateSymbolicLink(link, _root);

        FilePlan.Write(link, Planned("lib/main.dart", FileAction.Create, "main"));

        Assert.Equal("main", File.ReadAllText(Full("lib/main.dart")));
    }

    // covers: AC-20 (every target is the root joined with a relative path without empty, . or .. segments)
    [Theory]
    [InlineData("")]
    [InlineData("../escape.txt")]
    [InlineData("app/../../escape.txt")]
    [InlineData("./app.ts")]
    [InlineData("app//page.tsx")]
    [InlineData("/etc/passwd")]
    [InlineData("app\\page.tsx")]
    public void A_path_that_could_leave_the_folder_is_refused(string relative)
    {
        var error = Assert.Throws<CliException>(() => FilePlan.FullPath(_root, relative));

        Assert.Equal("cli.unsafe_path", error.Code);
        Assert.Equal(ExitCodes.Invalid, error.ExitCode);
    }

    // covers: AC-20 (template paths are checked by SourcePaths at run time)
    [Theory]
    [InlineData("../escape")]
    [InlineData("app/./page.tsx")]
    [InlineData("./README.md")]
    [InlineData("app//page.tsx")]
    [InlineData("/etc/passwd")]
    public void A_template_path_the_archive_rules_refuse_is_unsafe(string path)
    {
        var error = Assert.Throws<CliException>(() => FilePlan.CheckTemplatePaths(["README.md", path]));

        Assert.Equal("cli.unsafe_path", error.Code);
    }

    // covers: AC-20 (a failed write removes its temporary file and stops with cli.write_failed naming the path)
    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void A_write_the_file_system_refuses_is_write_failed_and_leaves_no_temporary_file()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes only.");
        Directory.CreateDirectory(Full("locked"));
        File.SetUnixFileMode(Full("locked"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        Assert.SkipWhen(Environment.UserName == "root", "root writes into a read only folder.");

        var error = Assert.Throws<CliException>(() => FilePlan.Write(_root, Planned("locked/app.ts", FileAction.Create, "x")));

        Assert.Equal("cli.write_failed", error.Code);
        Assert.Equal(ExitCodes.Failed, error.ExitCode);
        Assert.StartsWith("Could not write locked/app.ts", error.Detail, StringComparison.Ordinal);
        Assert.Equal("Check that you can write locked/app.ts, then run the same orvano init again.", error.Hint);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Full("locked")));
    }

    [Theory]
    [InlineData("Unchanged")]
    [InlineData("Kept")]
    [InlineData("Skip")]
    public void A_file_that_is_not_written_is_left_alone(string action)
    {
        File.WriteAllText(Full("orvano.json"), "mine");

        FilePlan.Write(_root, Planned("orvano.json", Enum.Parse<FileAction>(action), "theirs"));

        Assert.Equal("mine", File.ReadAllText(Full("orvano.json")));
    }

    // covers: AC-14 (the notice for remote settings that name an address only this machine or network reaches)
    [Theory]
    [InlineData("http://localhost:8080", true)]
    [InlineData("http://app.localhost", true)]
    [InlineData("http://127.0.0.1:58122", true)]
    [InlineData("http://[::1]:8080", true)]
    [InlineData("https://10.1.2.3", true)]
    [InlineData("https://172.16.0.1", true)]
    [InlineData("https://172.31.255.255", true)]
    [InlineData("https://192.168.1.10", true)]
    [InlineData("https://169.254.1.1", true)]
    [InlineData("https://100.64.0.1", true)]
    [InlineData("https://[fd00::1]", true)]
    [InlineData("https://[fe80::1]", true)]
    [InlineData("https://[::ffff:192.168.0.1]", true)]
    [InlineData("https://orvano.local", true)]
    [InlineData("https://box.internal", true)]
    [InlineData("https://nas.home.arpa", true)]
    [InlineData("https://orvano.example.com", false)]
    [InlineData("https://172.32.0.1", false)]
    [InlineData("https://100.128.0.1", false)]
    [InlineData("https://8.8.8.8", false)]
    [InlineData("https://[2001:db8::1]", false)]
    public void Local_and_private_addresses_are_told_apart_from_public_ones(string url, bool local) =>
        Assert.Equal(local, InitCommand.IsLocalHost(url));
}
