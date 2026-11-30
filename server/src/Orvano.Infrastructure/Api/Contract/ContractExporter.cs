using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Api.Conventions;

namespace Orvano.Infrastructure.Api.Contract;

/// <summary>What the export command was asked to do.</summary>
/// <param name="Check">Compare only; write nothing.</param>
/// <param name="Output">The output folder as given: <c>--output</c>, else <c>contract</c>. Resolved against the current directory.</param>
public sealed record ContractExportOptions(bool Check, string Output);

/// <summary>
/// Writes or checks the three contract files of the running host (spec 0007, "The export command"). Runs the endpoint
/// conventions and the lint first; any violation writes nothing.
/// </summary>
public sealed class ContractExporter(IServiceProvider services)
{
    /// <summary>The exit code: <c>0</c> done or current, <c>1</c> out of date or a violation, <c>2</c> a usage error.</summary>
    public async Task<int> RunAsync(ContractExportOptions options, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        var folder = Path.GetFullPath(options.Output);
        if (!Directory.Exists(folder))
        {
            await stderr.WriteLineAsync($"No folder at {folder}. Run from the repo root or pass --output.").ConfigureAwait(false);
            await stderr.WriteLineAsync(ContractDocument.Usage).ConfigureAwait(false);
            return 2;
        }

        var violations = new List<string>(EndpointConventionChecker.Check(services.GetServices<EndpointDataSource>(), allowHidden: false));
        ContractDocuments documents;
        try
        {
            documents = await services.GetRequiredService<ContractBuilder>().BuildAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException exception)
        {
            violations.Add(exception.Message);
            await WriteAllAsync(stderr, violations).ConfigureAwait(false);
            return 1;
        }

        violations.AddRange(ContractLint.Check(documents.OpenApi));
        if (violations.Count > 0)
        {
            await WriteAllAsync(stderr, violations).ConfigureAwait(false);
            return 1;
        }

        var files = ContractFiles.Render(documents);
        return options.Check
            ? await CheckAsync(files, folder, options.Output, stdout, stderr, cancellationToken).ConfigureAwait(false)
            : await WriteAsync(files, folder, options.Output, stdout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Compares generated files with the folder: the problem lines, or none when every file is current.</summary>
    internal static IReadOnlyList<string> Compare(IReadOnlyList<ContractFile> files, string folder, string display)
    {
        var problems = new List<string>();
        foreach (var file in files)
        {
            var path = Path.Combine(folder, file.Name);
            var shown = Display(display, file.Name);
            if (!File.Exists(path))
            {
                problems.Add($"{shown} is missing.");
                continue;
            }

            var existing = File.ReadAllBytes(path);
            if (!existing.AsSpan().SequenceEqual(file.Bytes))
            {
                problems.Add($"{shown} is out of date (first difference at line {FirstDifferentLine(ContractFiles.Text(file.Bytes), ContractFiles.Text(existing))}).");
            }
        }

        return problems;
    }

    /// <summary>The 1 based number of the first line that differs between two texts.</summary>
    internal static int FirstDifferentLine(string generated, string existing)
    {
        var a = generated.Split('\n');
        var b = existing.Split('\n');
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            if (i >= a.Length || i >= b.Length || !string.Equals(a[i], b[i], StringComparison.Ordinal))
            {
                return i + 1;
            }
        }

        return Math.Max(a.Length, b.Length);
    }

    private static async Task<int> CheckAsync(IReadOnlyList<ContractFile> files, string folder, string display, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        var problems = Compare(files, folder, display);
        if (problems.Count == 0)
        {
            await stdout.WriteLineAsync("The contract is current.".AsMemory(), cancellationToken).ConfigureAwait(false);
            return 0;
        }

        await WriteAllAsync(stderr, [.. problems, $"Run: {ContractDocument.ExportCommand}"]).ConfigureAwait(false);
        return 1;
    }

    private static async Task<int> WriteAsync(IReadOnlyList<ContractFile> files, string folder, string display, TextWriter stdout, CancellationToken cancellationToken)
    {
        foreach (var file in files)
        {
            var path = Path.Combine(folder, file.Name);
            if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(file.Bytes))
            {
                await stdout.WriteLineAsync($"unchanged {Display(display, file.Name)}".AsMemory(), cancellationToken).ConfigureAwait(false);
                continue;
            }

            await File.WriteAllBytesAsync(path, file.Bytes, cancellationToken).ConfigureAwait(false);
            await stdout.WriteLineAsync($"wrote {Display(display, file.Name)}".AsMemory(), cancellationToken).ConfigureAwait(false);
        }

        return 0;
    }

    private static string Display(string folder, string file) => folder.TrimEnd('/', '\\') + "/" + file;

    private static async Task WriteAllAsync(TextWriter writer, IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            await writer.WriteLineAsync(line).ConfigureAwait(false);
        }
    }
}
