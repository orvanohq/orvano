using Microsoft.Extensions.Options;
using Orvano.Wire.Functions;

namespace Orvano.Modules.Functions;

/// <summary>The <c>Functions</c> settings (spec 0055, "Configuration required"), validated at startup.</summary>
internal sealed class FunctionsOptions
{
    public const string Section = "Functions";

    /// <summary>
    /// The folder uploaded sources wait in between upload and build (Compose <c>ORVANO_FUNCTIONS_PATH</c>): an absolute
    /// path. Startup makes <c>projects/</c> and <c>tmp/</c> under it and stops when it cannot write there.
    /// </summary>
    public string SourcePath { get; set; } = "/var/lib/orvano/functions";

    /// <summary>Functions per project, 1 to 10,000.</summary>
    public int MaxPerProject { get; set; } = 100;

    /// <summary>Where the runtime images come from.</summary>
    public RuntimeOptions Runtimes { get; set; } = new();

    /// <summary>Upload caps, build limits, the log cap and retention.</summary>
    public BuildOptions Builds { get; set; } = new();

    /// <summary>The bounds and defaults of a function's run limits (spec 0060, AC-1).</summary>
    public RunOptions Runs { get; set; } = new();

    /// <summary>The project secret caps (spec 0060, AC-7).</summary>
    public SecretOptions Secrets { get; set; } = new();

    /// <summary>The deployment cap (spec 0060, AC-2 and AC-4).</summary>
    public DeploymentOptions Deployments { get; set; } = new();
}

/// <summary>The <c>Functions:Runs</c> settings (spec 0060, "Configuration required").</summary>
internal sealed class RunOptions
{
    /// <summary>The executor's own bounds for a run container (spec 0053): orvano's maxima never pass them (a unit test pins them).</summary>
    public const int ExecutorMaxTimeoutMs = 300_000;

    public const int ExecutorMaxMemoryMb = 2048;

    public const int ExecutorMaxConcurrency = 10;

    public const double ExecutorMaxCpus = 2;

    /// <summary>The timeout a function gets when its create names none.</summary>
    public const int DefaultTimeoutMs = 15_000;

    /// <summary>The lowest timeout and memory a function may ask for.</summary>
    public const int MinTimeoutMs = 1000;

    public const int MinMemoryMb = 128;

    /// <summary>The highest function timeout (1 second to 5 minutes).</summary>
    public TimeSpan MaxTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>The memory a function gets when its create names none (128 to <see cref="MaxMemoryMb"/>).</summary>
    public int DefaultMemoryMb { get; set; } = 256;

    /// <summary>The highest memory per run container (128 to 2,048).</summary>
    public int MaxMemoryMb { get; set; } = 1024;

    /// <summary>The concurrency a function gets when its create names none (1 to <see cref="MaxConcurrency"/>).</summary>
    public int DefaultConcurrency { get; set; } = 5;

    /// <summary>The highest concurrency (1 to 10).</summary>
    public int MaxConcurrency { get; set; } = 10;

    /// <summary>CPU share per run container (0.1 to 2).</summary>
    public double Cpus { get; set; } = 1;

    public int MaxTimeoutMs => (int)MaxTimeout.TotalMilliseconds;
}

/// <summary>The <c>Functions:Secrets</c> settings.</summary>
internal sealed class SecretOptions
{
    /// <summary>The most bytes of names and values a project's secrets may take together: the executor's 64 KiB less 16 KiB for feature 57's context.</summary>
    public const int MaxTotalBytes = 49_152;

    /// <summary>The most UTF-8 bytes of one value.</summary>
    public const int MaxValueBytes = 32_768;

    /// <summary>Secrets per project (1 to 90; the executor takes 100 variables and 10 stay for feature 57's context).</summary>
    public int MaxPerProject { get; set; } = 50;
}

/// <summary>The <c>Functions:Deployments</c> settings.</summary>
internal sealed class DeploymentOptions
{
    /// <summary>Deployments kept per function (1 to 100,000).</summary>
    public int MaxPerFunction { get; set; } = 1000;
}

/// <summary>The <c>Functions:Runtimes</c> settings.</summary>
internal sealed class RuntimeOptions
{
    /// <summary>The registry and path of the runtime images (Compose <c>ORVANO_RUNTIME_REGISTRY</c>), with no port and no tag.</summary>
    public string Registry { get; set; } = FunctionRuntimes.DefaultRegistry;
}

/// <summary>The <c>Functions:Builds</c> settings.</summary>
internal sealed class BuildOptions
{
    public const long MiB = 1024L * 1024;

    /// <summary>The executor's own most memory and longest timeout for a build (spec 0053): orvano never asks for more.</summary>
    public const int ExecutorMaxMemoryMb = 4096;

    public static readonly TimeSpan ExecutorMaxTimeout = TimeSpan.FromMinutes(30);

    /// <summary>The largest upload as sent, in MiB (1 to 1,024).</summary>
    public int MaxUploadMb { get; set; } = 100;

    /// <summary>The largest unpacked source as a tar, in MiB (1 to 4,096 and at least <see cref="MaxUploadMb"/>).</summary>
    public int MaxSourceMb { get; set; } = 256;

    /// <summary>The most entries a source may hold (1 to 1,000,000).</summary>
    public int MaxSourceEntries { get; set; } = 50_000;

    /// <summary>Queued plus building builds per project (1 to 100).</summary>
    public int MaxActivePerProject { get; set; } = 5;

    /// <summary>Memory per build in MiB (64 to 4,096).</summary>
    public int MemoryMb { get; set; } = 2048;

    /// <summary>CPU share per build (0.1 to 4).</summary>
    public double Cpus { get; set; } = 1;

    /// <summary>How long a build may run once accepted (1 minute to 30 minutes).</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>How long a build may wait for the executor (1 minute to 24 hours).</summary>
    public TimeSpan QueueTimeout { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Stored log per build in bytes (64 KiB to 50 MiB).</summary>
    public long MaxLogBytes { get; set; } = 5 * MiB;

    /// <summary>Log reads of one project waiting at once (1 to 1,000).</summary>
    public int MaxLogWaitersPerProject { get; set; } = 20;

    /// <summary>Succeeded builds kept per function (1 to 1,000).</summary>
    public int KeepSucceeded { get; set; } = 10;

    /// <summary>How long failed and canceled builds are kept (1 to 365 days).</summary>
    public TimeSpan KeepFinished { get; set; } = TimeSpan.FromDays(30);

    /// <summary>The largest inline deploy body as sent, in MiB (1 to 32, spec 0060, AC-3).</summary>
    public int MaxInlineMb { get; set; } = 5;

    public long MaxInlineBytes => MaxInlineMb * MiB;

    public long MaxUploadBytes => MaxUploadMb * MiB;

    public long MaxSourceBytes => MaxSourceMb * MiB;
}

/// <summary>Checks <see cref="FunctionsOptions"/> at startup; each message names its setting.</summary>
internal sealed class FunctionsOptionsValidator : IValidateOptions<FunctionsOptions>
{
    public ValidateOptionsResult Validate(string? name, FunctionsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = Check(options);
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    public static List<string> Check(FunctionsOptions o)
    {
        var errors = new List<string>();
        void Need(bool ok, string setting, string rule)
        {
            if (!ok)
            {
                errors.Add($"The setting Functions:{setting} {rule}.");
            }
        }

        var b = o.Builds;
        Need(!string.IsNullOrWhiteSpace(o.SourcePath) && Path.IsPathFullyQualified(o.SourcePath), "SourcePath", "must be an absolute path");
        Need(o.MaxPerProject is >= 1 and <= 10_000, "MaxPerProject", "must be from 1 to 10000");
        Need(FunctionRuntimes.IsValidRegistry(o.Runtimes.Registry), "Runtimes:Registry",
            "must be lowercase registry and path components such as ghcr.io/orvanohq, with no port and no tag");
        Need(b.MaxUploadMb is >= 1 and <= 1024, "Builds:MaxUploadMb", "must be from 1 to 1024");
        Need(b.MaxSourceMb is >= 1 and <= 4096 && b.MaxSourceMb >= b.MaxUploadMb, "Builds:MaxSourceMb", "must be from 1 to 4096 and at least Functions:Builds:MaxUploadMb");
        Need(b.MaxSourceEntries is >= 1 and <= 1_000_000, "Builds:MaxSourceEntries", "must be from 1 to 1000000");
        Need(b.MaxActivePerProject is >= 1 and <= 100, "Builds:MaxActivePerProject", "must be from 1 to 100");
        Need(b.MemoryMb is >= 64 and <= BuildOptions.ExecutorMaxMemoryMb, "Builds:MemoryMb",
            "must be from 64 to 4096, the executor's Builds:MaxMemoryMb default");
        Need(b.Cpus is >= 0.1 and <= 4, "Builds:Cpus", "must be from 0.1 to 4");
        Need(b.Timeout >= TimeSpan.FromMinutes(1) && b.Timeout <= BuildOptions.ExecutorMaxTimeout, "Builds:Timeout",
            "must be from 1 minute to 30 minutes, the executor's Builds:MaxTimeout default");
        Need(b.QueueTimeout >= TimeSpan.FromMinutes(1) && b.QueueTimeout <= TimeSpan.FromHours(24), "Builds:QueueTimeout", "must be from 1 minute to 24 hours");
        Need(b.MaxLogBytes is >= 64 * 1024 and <= 50 * BuildOptions.MiB, "Builds:MaxLogBytes", "must be from 65536 to 52428800");
        Need(b.MaxLogWaitersPerProject is >= 1 and <= 1000, "Builds:MaxLogWaitersPerProject", "must be from 1 to 1000");
        Need(b.KeepSucceeded is >= 1 and <= 1000, "Builds:KeepSucceeded", "must be from 1 to 1000");
        Need(b.KeepFinished >= TimeSpan.FromDays(1) && b.KeepFinished <= TimeSpan.FromDays(365), "Builds:KeepFinished", "must be from 1 to 365 days");
        Need(b.MaxInlineMb is >= 1 and <= 32, "Builds:MaxInlineMb", "must be from 1 to 32");
        var r = o.Runs;
        Need(r.MaxTimeout >= TimeSpan.FromSeconds(1) && r.MaxTimeout <= TimeSpan.FromMilliseconds(RunOptions.ExecutorMaxTimeoutMs)
             && r.MaxTimeout.Ticks % TimeSpan.TicksPerMillisecond == 0, "Runs:MaxTimeout",
            "must be from 1 second to 5 minutes, the executor's highest invocation timeout, in whole milliseconds");
        Need(r.MaxMemoryMb is >= RunOptions.MinMemoryMb and <= RunOptions.ExecutorMaxMemoryMb, "Runs:MaxMemoryMb",
            "must be from 128 to 2048, the executor's Sandbox:MaxMemoryMb default");
        Need(r.DefaultMemoryMb >= RunOptions.MinMemoryMb && r.DefaultMemoryMb <= r.MaxMemoryMb, "Runs:DefaultMemoryMb", "must be from 128 to Functions:Runs:MaxMemoryMb");
        Need(r.MaxConcurrency is >= 1 and <= RunOptions.ExecutorMaxConcurrency, "Runs:MaxConcurrency",
            "must be from 1 to 10, the executor's Sandbox:MaxContainersPerProject default");
        Need(r.DefaultConcurrency >= 1 && r.DefaultConcurrency <= r.MaxConcurrency, "Runs:DefaultConcurrency", "must be from 1 to Functions:Runs:MaxConcurrency");
        Need(r.Cpus is >= 0.1 and <= RunOptions.ExecutorMaxCpus, "Runs:Cpus", "must be from 0.1 to 2, the executor's Sandbox:MaxCpus default");
        Need(o.Secrets.MaxPerProject is >= 1 and <= 90, "Secrets:MaxPerProject", "must be from 1 to 90");
        Need(o.Deployments.MaxPerFunction is >= 1 and <= 100_000, "Deployments:MaxPerFunction", "must be from 1 to 100000");
        return errors;
    }
}
