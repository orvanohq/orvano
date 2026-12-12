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
        return errors;
    }
}
