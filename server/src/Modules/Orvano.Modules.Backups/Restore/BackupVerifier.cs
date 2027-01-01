using System.Security.Cryptography;
using Orvano.Contracts;
using Orvano.Infrastructure.Secrets;
using Orvano.Infrastructure.Versions;
using Orvano.Modules.Backups.Engine;
using Orvano.Modules.Backups.Targets;
using Orvano.Wire.Ids;
using Orvano.Wire.Versions;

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
    public const string MigrationsIncompatible = "migrations_incompatible";
    public const string BadInput = "bad_input";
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
/// matches under the unwrapped data key, it holds a database dump, every file has its size and SHA-256, every archive's
/// entries can be put back (<see cref="ArchiveRestore.CheckAsync"/>), and its version is not newer than this image's.
/// Changes nothing.
/// </summary>
internal sealed class BackupVerifier(BackupKeys keys, IEnumerable<IBackedUpRoot> roots)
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

            if (manifest.Database is null)
            {
                throw new RestoreException(RestoreReasons.VerifyFailed, $"Backup {id} holds no database dump.");
            }

            foreach (var file in manifest.Files)
            {
                await CheckFileAsync(source, manifest, key, file, cancellationToken).ConfigureAwait(false);
            }

            if (ReleaseVersion.Compare(manifest.OrvanoVersion, OrvanoVersion.Current) > 0)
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

        return ReleaseVersion.Compare(manifest.OrvanoVersion, OrvanoVersion.Current) > 0 ? RestoreReasons.NewerVersion : null;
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

    private async Task CheckFileAsync(IBackupTarget source, BackupManifest manifest, BackupKey key, ManifestFile file, CancellationToken cancellationToken)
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
            using var hashing = new HashingReadStream(stream);
            if (roots.FirstOrDefault(r => r.Role == file.Role) is { } root)
            {
                await CheckArchiveAsync(root, manifest, key, file, hashing, cancellationToken).ConfigureAwait(false);
            }

            var buffer = new byte[1024 * 1024];
            while (await hashing.ReadAsync(buffer, cancellationToken).ConfigureAwait(false) > 0)
            {
                // Only the hash and the length count.
            }

            if (hashing.BytesRead != file.Bytes || !string.Equals(hashing.Finish(), file.Sha256, StringComparison.Ordinal))
            {
                throw new RestoreException(RestoreReasons.VerifyFailed, $"The file {file.Name} of backup {manifest.Id} does not match its manifest.");
            }
        }
    }

    // In the same read as the hash, so an archive is not fetched once more.
    private static async Task CheckArchiveAsync(IBackedUpRoot root, BackupManifest manifest, BackupKey key, ManifestFile file, Stream encrypted, CancellationToken cancellationToken)
    {
        try
        {
            var plain = key.Decrypt(encrypted, file.Name);
            await using (plain.ConfigureAwait(false))
            {
                await ArchiveRestore.CheckAsync(root, plain, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is CryptographicException or InvalidDataException or EndOfStreamException)
        {
            throw new RestoreException(RestoreReasons.VerifyFailed, $"The file {file.Name} of backup {manifest.Id} cannot be read: it was changed or cut.", inner: exception);
        }
        catch (NotSupportedException exception)
        {
            // An entry type .NET does not read, such as a sparse file.
            throw new RestoreException(RestoreReasons.VerifyFailed, $"The {root.Role} archive holds an entry that is not a file or a folder.", inner: exception);
        }
    }
}
