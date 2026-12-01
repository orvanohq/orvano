using Npgsql;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Secrets;

/// <summary>
/// Protects a secret for storage and opens it again (spec 0009). A value is encrypted under its scope's data key and
/// bound to its scope, purpose and context, so it opens nowhere else. Keep the bytes in a <c>bytea</c> column; open
/// them only at the moment the secret is used. Scoped.
/// </summary>
public interface ISecretProtector
{
    /// <summary>
    /// Encrypts the value. The scope's data key is made on first use, in its own short transaction, before the value
    /// can be stored; in a dry run a throwaway key is used and nothing is written. Throws
    /// <see cref="ArgumentException"/> for an unset scope, a purpose or context that breaks its grammar, or text that is
    /// not valid Unicode; <see cref="SecretProtectionException"/> when the key cannot be read.
    /// </summary>
    /// <param name="scope">The instance, or the project the secret belongs to.</param>
    /// <param name="purpose">What the secret is for: 2 to 4 lowercase snake_case parts, such as <c>email.smtp.password</c>. Keep it as a constant.</param>
    /// <param name="value">The secret.</param>
    /// <param name="context">What pins the value to its place, usually its row's ID, or <see langword="null"/>. 1 to 200 characters. Never logged.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The protected bytes: the value's <c>UTF-8</c> length plus 45 bytes.</returns>
    Task<byte[]> ProtectAsync(SecretScope scope, string purpose, SecretValue value, string? context, CancellationToken cancellationToken);

    /// <summary>
    /// Opens a protected value with the same scope, purpose and context it was protected with. Never makes a key.
    /// Throws <see cref="SecretProtectionException"/> with its <see cref="SecretProtectionException.Reason"/>;
    /// <see cref="SecretFailure.KeyNotFound"/> means the secret is gone for good and must be set again.
    /// </summary>
    Task<SecretValue> UnprotectAsync(SecretScope scope, string purpose, ReadOnlyMemory<byte> protectedValue, string? context, CancellationToken cancellationToken);
}

/// <summary>Data key housekeeping for the features that own projects and operations. Scoped.</summary>
public interface ISecretKeys
{
    /// <summary>
    /// Deletes the project's data key and writes its audit row inside the caller's open transaction, on an app login
    /// connection (never a tenant transaction). After the commit, every value of the project fails with
    /// <see cref="SecretFailure.KeyNotFound"/>. Returns whether a key existed. Throws
    /// <see cref="InvalidOperationException"/> without the caller's open transaction.
    /// </summary>
    Task<bool> DeleteProjectKeyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DateTimeOffset occurredAt, CancellationToken cancellationToken);

    /// <summary>The current master key ID, the number of data keys, and how many still need each previous master key.</summary>
    Task<SecretKeyStatus> GetStatusAsync(CancellationToken cancellationToken);
}

/// <summary>Where the data keys stand against the master keys.</summary>
/// <param name="CurrentMasterKeyId">The ID of the current master key.</param>
/// <param name="DataKeys">How many data keys exist.</param>
/// <param name="PreviousMasterKeys">Each configured previous master key and how many data keys it still wraps.</param>
public sealed record SecretKeyStatus(string CurrentMasterKeyId, long DataKeys, IReadOnlyList<MasterKeyUse> PreviousMasterKeys);

/// <summary>How many data keys one master key still wraps.</summary>
/// <param name="MasterKeyId">The master key's ID.</param>
/// <param name="DataKeys">The number of data keys it wraps.</param>
public sealed record MasterKeyUse(string MasterKeyId, long DataKeys);
