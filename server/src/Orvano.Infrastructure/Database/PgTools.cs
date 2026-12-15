using System.ComponentModel;
using System.Diagnostics;
using Npgsql;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// Starts <c>pg_dump</c> and <c>pg_restore</c> 17 for backups and restores (spec 0092, AC-8): an argument list, never a
/// shell; the owner login's host, port, user and database in <c>PG*</c> variables and its password only in the child's
/// <c>PGPASSWORD</c>; <c>LD_LIBRARY_PATH</c> set to the private <c>lib/</c> folder for that child only. The child gets no
/// other variable of this process but a few harmless ones (<c>PATH</c>, <c>HOME</c>, <c>TMPDIR</c> and Docker's, which
/// the test wrapper needs), so no master key or other setting reaches it. Its error output is read and thrown away: it
/// may name rows or paths, so it never reaches a log line, an answer or an event.
/// </summary>
public sealed class PgTools(DatabaseLogins logins)
{
    /// <summary>The major version of the bundled tools.</summary>
    public const int SupportedMajor = 17;

    /// <summary>The tools Orvano starts.</summary>
    public static IReadOnlyList<string> Tools { get; } = ["pg_dump", "pg_restore"];

    private static readonly string[] PassedVariables = ["PATH", "HOME", "TMPDIR", "DOCKER_HOST", "DOCKER_CONFIG", "DOCKER_CONTEXT"];

    /// <summary>
    /// Runs <paramref name="tool"/> from <paramref name="toolsPath"/> with <paramref name="arguments"/> against the
    /// owner login and answers its exit code. <paramref name="writeInput"/>, when given, writes the child's standard
    /// input (closed after it returns); <paramref name="readOutput"/> reads its standard output to the end. Cancelling
    /// kills the child.
    /// </summary>
    public async Task<int> RunAsync(
        string toolsPath,
        string tool,
        IReadOnlyList<string> arguments,
        Func<Stream, CancellationToken, Task>? writeInput,
        Func<Stream, CancellationToken, Task> readOutput,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(readOutput);
        using var process = new Process { StartInfo = StartInfo(toolsPath, tool, arguments, writeInput is not null) };
        try
        {
            process.Start();
        }
        catch (Win32Exception exception)
        {
            throw new PgToolsMissingException($"Could not start {tool} from {toolsPath}.", exception);
        }

        await using var kill = cancellationToken.Register(() => Kill(process));
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None);
        var output = readOutput(process.StandardOutput.BaseStream, cancellationToken);
        Task input = Task.CompletedTask;
        if (writeInput is not null)
        {
            input = WriteInputAsync(process, writeInput, cancellationToken);
        }

        try
        {
            await Task.WhenAll(output, input).ConfigureAwait(false);
        }
        catch
        {
            Kill(process);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        await errors.ConfigureAwait(false);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return process.ExitCode;
    }

    /// <summary>The first line of <c>&lt;tool&gt; --version</c>, or <see langword="null"/> when the tool cannot start.</summary>
    public static async Task<string?> VersionAsync(string toolsPath, string tool, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(ToolPath(toolsPath, tool))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add("--version");
        Prepare(info, toolsPath);
        try
        {
            using var process = Process.Start(info)!;
            var text = await process.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return process.ExitCode == 0 ? text.Split('\n', 2)[0].Trim() : null;
        }
        catch (Win32Exception)
        {
            return null;
        }
    }

    private ProcessStartInfo StartInfo(string toolsPath, string tool, IReadOnlyList<string> arguments, bool input)
    {
        var info = new ProcessStartInfo(ToolPath(toolsPath, tool))
        {
            UseShellExecute = false,
            RedirectStandardInput = input,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        Prepare(info, toolsPath);
        var owner = new NpgsqlConnectionStringBuilder(logins.OwnerConnectionString);
        info.Environment["PGHOST"] = owner.Host ?? "localhost";
        info.Environment["PGPORT"] = owner.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        info.Environment["PGUSER"] = logins.OwnerUser;
        info.Environment["PGDATABASE"] = logins.Database;
        info.Environment["PGPASSWORD"] = logins.OwnerPassword;
        info.Environment["PGAPPNAME"] = "orvano-backup";
        info.Environment["PGSSLMODE"] = owner.SslMode switch
        {
            SslMode.Disable => "disable",
            SslMode.Allow => "allow",
            SslMode.Require => "require",
            SslMode.VerifyCA => "verify-ca",
            SslMode.VerifyFull => "verify-full",
            _ => "prefer",
        };

        // The certificate files the app's connection string names, as paths only, so verify-ca and verify-full work for the tools too.
        SetIfNamed(info, "PGSSLROOTCERT", owner.RootCertificate);
        SetIfNamed(info, "PGSSLCERT", owner.SslCertificate);
        SetIfNamed(info, "PGSSLKEY", owner.SslKey);
        return info;
    }

    private static void SetIfNamed(ProcessStartInfo info, string name, string? path)
    {
        if (!string.IsNullOrEmpty(path))
        {
            info.Environment[name] = path;
        }
    }

    private static void Prepare(ProcessStartInfo info, string toolsPath)
    {
        var passed = PassedVariables.Select(name => (name, value: Environment.GetEnvironmentVariable(name))).ToList();
        info.Environment.Clear();
        foreach (var (name, value) in passed)
        {
            if (value is not null)
            {
                info.Environment[name] = value;
            }
        }

        info.Environment["LD_LIBRARY_PATH"] = Path.Combine(toolsPath, "lib");
        info.Environment["PGPASSFILE"] = "/dev/null";
    }

    private static string ToolPath(string toolsPath, string tool)
    {
        if (!Tools.Contains(tool, StringComparer.Ordinal))
        {
            throw new ArgumentException($"Orvano starts only {string.Join(" and ", Tools)}.", nameof(tool));
        }

        ArgumentException.ThrowIfNullOrEmpty(toolsPath);
        return Path.Combine(toolsPath, "bin", tool);
    }

    private static async Task WriteInputAsync(Process process, Func<Stream, CancellationToken, Task> writeInput, CancellationToken cancellationToken)
    {
        var stdin = process.StandardInput.BaseStream;
        try
        {
            await writeInput(stdin, cancellationToken).ConfigureAwait(false);
            await stdin.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            process.StandardInput.Close();
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // It already ended.
        }
    }
}

/// <summary><c>pg_dump</c> or <c>pg_restore</c> could not be started from <c>Backups:PgToolsPath</c>.</summary>
public sealed class PgToolsMissingException : Exception
{
    /// <summary>Creates the exception.</summary>
    public PgToolsMissingException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public PgToolsMissingException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and its cause.</summary>
    public PgToolsMissingException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
