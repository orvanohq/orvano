using Microsoft.Extensions.Options;

namespace Orvano.Infrastructure.Secrets;

/// <summary>
/// The <c>Secrets</c> settings (spec 0009, "Configuration required"): where the master key comes from, the previous
/// master keys of a rotation, and two tuning values. Checked at startup; every error names its setting and never shows
/// a key or part of one.
/// </summary>
public sealed class SecretsOptions
{
    /// <summary>The section name.</summary>
    public const string Section = "Secrets";

    /// <summary>The current master key: standard base64 of 32 random bytes, as <c>openssl rand -base64 32</c> prints it.</summary>
    public string? MasterKey { get; set; }

    /// <summary>A path to a file holding the current master key as base64. Exactly one of this and <see cref="MasterKey"/> is set.</summary>
    public string? MasterKeyFile { get; set; }

    /// <summary>Old master keys, separated by commas. Needed only during a rotation or after restoring an old backup.</summary>
    public string? PreviousMasterKeys { get; set; }

    /// <summary>A path to a file with one old master key per line.</summary>
    public string? PreviousMasterKeysFile { get; set; }

    /// <summary>How long an unwrapped data key stays in memory: <c>00:00:00</c> (off) to <c>01:00:00</c>. Default 5 minutes.</summary>
    public TimeSpan DataKeyCacheTtl { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How many data keys one batch of the rewrap job handles: 1 to 1,000. Default 100.</summary>
    public int RewrapBatchSize { get; set; } = 100;
}

/// <summary>Checks <see cref="SecretsOptions"/> at startup, reading key files the same way the keyring does.</summary>
internal sealed class SecretsOptionsValidator : IValidateOptions<SecretsOptions>
{
    public ValidateOptionsResult Validate(string? name, SecretsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        if (options.DataKeyCacheTtl < TimeSpan.Zero || options.DataKeyCacheTtl > TimeSpan.FromHours(1))
        {
            errors.Add("The setting Secrets:DataKeyCacheTtl must be between 00:00:00 and 01:00:00.");
        }

        if (options.RewrapBatchSize is < 1 or > 1000)
        {
            errors.Add("The setting Secrets:RewrapBatchSize must be between 1 and 1000.");
        }

        if (!MasterKeyMaterial.TryLoad(options, out var material, out var error))
        {
            errors.Add(error!);
        }
        else
        {
            material!.Dispose();
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
