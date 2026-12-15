using System.Security.Cryptography;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Backups.Engine;
using Orvano.Modules.Backups.Targets;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Backups.Restore;

/// <summary>Why a restore or a verify stopped, with the stable reason the CLI maps to its exit classes (spec 0092, AC-14).</summary>
internal sealed class RestoreException(string reason, string message, BackupId? safetyBackupId = null, Exception? inner = null) : Exception(message, inner)
{
    public string Reason { get; } = reason;

    public BackupId? SafetyBackupId { get; } = safetyBackupId;
}

/// <summary>The reasons a verify or restore answers (spec 0092, AC-14 and AC-15).</summary>
internal static class RestoreReasons
{
    public const string NotFound = "not_found";
    public const string KeyMissing = "key_missing";
    public const string VerifyFailed = "verify_failed";
    public const string NewerVersion = "newer_version";
    public const string NotInstance = "not_instance";
    public const string OutOfSpace = "out_of_space";
    public const string Privileges = "privileges";
    public const string NotEmpty = "not_empty";
    public const string RestoreFailed = "restore_failed";
    public const string StoreMismatch = "store_mismatch";
    public const string InProgress = "in_progress";
}

/// <summary>A backup that passed <see cref="BackupVerifier"/>, with its open data key. Dispose it to wipe the key.</summary>
internal sealed class VerifiedBackup(BackupManifest manifest, BackupKey key) : IDisposable
{
    public BackupManifest Manifest { get; } = manifest;

    public BackupKey Key { get; } = key;

    public void Dispose() => Key.Dispose();
}

/// <summary>
/// The verify of spec 0092, AC-14: the manifest parses and names its own ID, its master key is configured, its MAC
/// matches under the unwrapped data key, every file has its size and SHA-256, and its version is not newer than this
/// image's. Changes nothing.
/// </summary>
internal sealed class BackupVerifier(BackupKeys keys)
{
    public async Task<VerifiedBackup> VerifyAsync(IBackupTarget source, BackupId id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        var bytes = await source.ReadManifestAsync(id, cancellationToken).ConfigureAwait(false)
            ?? throw new RestoreException(RestoreReasons.NotFound, $"There is no complete backup {id} there.");
        var manifest = BackupManifest.TryParse(bytes);
        if (manifest is null || manifest.Id != id)
        {
            throw new RestoreException(RestoreReasons.VerifyFailed, $"The manifest of backup {id} cannot be read.");
        }

        var key = Open(manifest);
        try
        {
            if (!manifest.Verify(key))
            {
                throw new RestoreException(RestoreReasons.VerifyFailed, $"The manifest of backup {id} was changed: its MAC does not match.");
            }

            foreach (var file in manifest.Files)
            {
                await CheckFileAsync(source, manifest, file, cancellationToken).ConfigureAwait(false);
            }

            if (Versions.Compare(manifest.OrvanoVersion, OrvanoVersion.Current) > 0)
            {
                throw new RestoreException(RestoreReasons.NewerVersion,
                    $"Backup {id} was made by Orvano {manifest.OrvanoVersion}, newer than this server's {OrvanoVersion.Current}. Install Orvano {manifest.OrvanoVersion}, restore, then upgrade.");
            }

            return new VerifiedBackup(manifest, key);
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    /// <summary>Why a backup cannot be used here without reading its files, or <see langword="null"/> (for a list).</summary>
    public string? QuickReason(BackupManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (!keys.IsConfigured(manifest.MasterKeyId))
        {
            return RestoreReasons.KeyMissing;
        }

        return Versions.Compare(manifest.OrvanoVersion, OrvanoVersion.Current) > 0 ? RestoreReasons.NewerVersion : null;
    }

    private BackupKey Open(BackupManifest manifest)
    {
        if (!keys.IsConfigured(manifest.MasterKeyId))
        {
            throw new RestoreException(RestoreReasons.KeyMissing,
                $"Backup {manifest.Id} is sealed by master key {manifest.MasterKeyId}, which this server does not have. Put that key in ORVANO_MASTER_KEY in the server's .env and try again.");
        }

        try
        {
            return keys.Open(manifest.Id.Value, manifest.MasterKeyId, manifest.WrappedKey);
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException)
        {
            throw new RestoreException(RestoreReasons.VerifyFailed, $"The data key of backup {manifest.Id} does not open with master key {manifest.MasterKeyId}.", inner: exception);
        }
    }

    private static async Task CheckFileAsync(IBackupTarget source, BackupManifest manifest, ManifestFile file, CancellationToken cancellationToken)
    {
        Stream stream;
        try
        {
            stream = await source.OpenReadAsync(manifest.Id, file.Name, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new RestoreException(RestoreReasons.VerifyFailed, $"Backup {manifest.Id} lacks its file {file.Name}.", inner: exception);
        }

        await using (stream.ConfigureAwait(false))
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[1024 * 1024];
            long length = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                length += read;
            }

            if (length != file.Bytes || !string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), file.Sha256, StringComparison.Ordinal))
            {
                throw new RestoreException(RestoreReasons.VerifyFailed, $"The file {file.Name} of backup {manifest.Id} does not match its manifest.");
            }
        }
    }
}

/// <summary>Compares Orvano versions by their numeric core (<c>0.3.0-dev</c> reads as <c>0.3.0</c>); an unreadable one compares equal.</summary>
internal static class Versions
{
    public static int Compare(string left, string right) =>
        Core(left) is { } a && Core(right) is { } b ? a.CompareTo(b) : 0;

    private static Version? Core(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var core = text.Split('-', '+')[0];
        return Version.TryParse(core, out var version) ? version : null;
    }
}
