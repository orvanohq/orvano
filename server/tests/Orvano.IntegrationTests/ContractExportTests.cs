using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Api.Contract;
using static Orvano.IntegrationTests.ApiTestHost;

namespace Orvano.IntegrationTests;

/// <summary>The export command, its check mode and the drift test (spec 0007, AC-1, AC-2, AC-15).</summary>
public sealed class ContractExportTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("orvano-contract-").FullName;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    // ---- AC-1: export ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Export_writes_every_file_then_leaves_them_unchanged()
    {
        await using var host = new OrvanoAppFactory(UnreachableDatabase);
        var (code, output, _) = await ExportAsync(host, check: false);
        var names = ContractFiles.Render(await host.Services.GetRequiredService<ContractBuilder>().BuildAsync(Cancel)).Select(f => f.Name).ToList();

        Assert.Equal(0, code);
        Assert.Equal(names.Select(n => $"wrote {_folder}/{n}"), output);
        var first = names.ToDictionary(n => n, n => File.ReadAllBytes(Path.Combine(_folder, n)));

        (code, output, _) = await ExportAsync(host, check: false);

        Assert.Equal(0, code);
        Assert.Equal(names.Select(n => $"unchanged {_folder}/{n}"), output);
        foreach (var name in names)
        {
            var bytes = File.ReadAllBytes(Path.Combine(_folder, name));
            Assert.Equal(first[name], bytes);
            Assert.DoesNotContain((byte)'\r', bytes);
            Assert.Equal((byte)'\n', bytes[^1]);
            Assert.NotEqual((byte)'\n', bytes[^2]);
            Assert.False(bytes is [0xEF, 0xBB, 0xBF, ..], $"{name} starts with a byte order mark.");
        }
    }

    [Fact]
    public async Task Export_leaves_other_files_in_the_folder_alone()
    {
        await using var host = new OrvanoAppFactory(UnreachableDatabase);
        await File.WriteAllTextAsync(Path.Combine(_folder, "README.md"), "kept", Cancel);

        await ExportAsync(host, check: false);

        Assert.Equal("kept", await File.ReadAllTextAsync(Path.Combine(_folder, "README.md"), Cancel));
    }

    // ---- AC-2: check ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Check_passes_when_current_and_names_the_file_and_line_when_not()
    {
        await using var host = new OrvanoAppFactory(UnreachableDatabase);
        await ExportAsync(host, check: false);

        var (code, output, errors) = await ExportAsync(host, check: true);
        Assert.Equal(0, code);
        Assert.Equal(["The contract is current."], output);
        Assert.Empty(errors);

        var openApi = Path.Combine(_folder, ContractDocument.OpenApiFile);
        var lines = (await File.ReadAllTextAsync(openApi, Cancel)).Split('\n');
        lines[2] = lines[2] + " ";
        await File.WriteAllTextAsync(openApi, string.Join('\n', lines), Cancel);
        var before = await File.ReadAllBytesAsync(openApi, Cancel);

        (code, output, errors) = await ExportAsync(host, check: true);
        Assert.Equal(1, code);
        Assert.Empty(output);
        Assert.Equal([$"{_folder}/openapi.json is out of date (first difference at line 3).", $"Run: {ContractDocument.ExportCommand}"], errors);
        Assert.Equal(before, await File.ReadAllBytesAsync(openApi, Cancel));

        File.Delete(openApi);
        (code, _, errors) = await ExportAsync(host, check: true);
        Assert.Equal(1, code);
        Assert.Contains($"{_folder}/openapi.json is missing.", errors);
        Assert.False(File.Exists(openApi), "Check mode wrote a file.");
    }

    [Fact]
    public async Task A_missing_output_folder_exits_2_with_the_usage_line()
    {
        await using var host = new OrvanoAppFactory(UnreachableDatabase);
        var missing = Path.Combine(_folder, "nope");

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await host.Services.GetRequiredService<ContractExporter>().RunAsync(new ContractExportOptions(false, missing), stdout, stderr, Cancel);

        Assert.Equal(2, code);
        Assert.Equal([$"No folder at {missing}. Run from the repo root or pass --output.", ContractDocument.Usage], Lines(stderr));
    }

    // ---- AC-15: drift and the process test --------------------------------------------------------------------------

    [Fact]
    public async Task The_committed_contract_matches_the_real_host()
    {
        await using var host = new OrvanoAppFactory(UnreachableDatabase);
        var files = ContractFiles.Render(await host.Services.GetRequiredService<ContractBuilder>().BuildAsync(Cancel));

        var problems = ContractExporter.Compare(files, Path.Combine(ContractCases.RepoRoot, "contract"), "contract");

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, [.. problems, $"Run: {ContractDocument.ExportCommand}"]));
    }

    [Fact]
    public async Task The_built_host_checks_the_contract_with_no_database_setting()
    {
        var (code, output, errors) = await RunHostAsync(["contract", "export", "--check", "--output", Path.Combine(ContractCases.RepoRoot, "contract")], new Dictionary<string, string?>());

        Assert.True(code == 0, $"Exit {code}: {errors}");
        Assert.Contains("The contract is current.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_built_host_checks_the_contract_with_no_master_key()
    {
        // Spec 0009, AC-5: contract mode never reads the Secrets settings, so a build machine needs no key.
        var (code, output, errors) = await RunHostAsync(["contract", "export", "--check", "--output", Path.Combine(ContractCases.RepoRoot, "contract")],
            new Dictionary<string, string?> { ["Secrets__MasterKey"] = null, ["Secrets__MasterKeyFile"] = null });

        Assert.True(code == 0, $"Exit {code}: {errors}");
        Assert.Contains("The contract is current.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_built_host_ignores_settings_from_the_environment()
    {
        // A value that fails validation in a normal start.
        var (code, _, errors) = await RunHostAsync(["contract", "export", "--check", "--output", Path.Combine(ContractCases.RepoRoot, "contract")],
            new Dictionary<string, string?> { ["Api__RateLimits__User"] = "0", ["Console__RootPath"] = "/nowhere" });

        Assert.True(code == 0, $"Exit {code}: {errors}");
    }

    [Theory]
    [InlineData("contract")]
    [InlineData("contract", "nonsense")]
    [InlineData("contract", "export", "--what")]
    [InlineData("contract", "export", "--output")]
    public async Task A_wrong_argument_exits_2_with_the_usage_line(params string[] args)
    {
        var (code, _, errors) = await RunHostAsync(args, new Dictionary<string, string?>());

        Assert.Equal(2, code);
        Assert.Equal(ContractDocument.Usage, errors.Trim());
    }

    private async Task<(int Code, string[] Output, string[] Errors)> ExportAsync(OrvanoAppFactory host, bool check)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await host.Services.GetRequiredService<ContractExporter>().RunAsync(new ContractExportOptions(check, _folder), stdout, stderr, Cancel);
        return (code, Lines(stdout), Lines(stderr));
    }

    private static string[] Lines(StringWriter writer) =>
        writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // Runs the built Orvano.Host.dll as its own process, with no connection string in its environment.
    private static async Task<(int Code, string Output, string Errors)> RunHostAsync(string[] args, IReadOnlyDictionary<string, string?> environment)
    {
        var configuration = typeof(ContractExportTests).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyConfigurationAttribute), false)
            .OfType<System.Reflection.AssemblyConfigurationAttribute>().Single().Configuration;
        var dll = Path.Combine(ContractCases.RepoRoot, "server", "src", "Orvano.Host", "bin", configuration, "net10.0", "Orvano.Host.dll");
        Assert.True(File.Exists(dll), $"Build the host first: {dll} is missing.");

        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = ContractCases.RepoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(dll);
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("ConnectionStrings", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            start.Environment.Remove(key);
        }

        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("Secrets", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            start.Environment.Remove(key);
        }

        foreach (var (key, value) in environment)
        {
            start.Environment[key] = value;
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(Cancel);
        var errors = process.StandardError.ReadToEndAsync(Cancel);
        await process.WaitForExitAsync(Cancel);
        return (process.ExitCode, await output, await errors);
    }
}
