namespace Orvano.Infrastructure.Secrets;

/// <summary>Why a protected value could not be opened (spec 0009, "Unprotect").</summary>
public enum SecretFailure
{
    /// <summary>The bytes are not a value (or a wrapped data key) of a version this server knows.</summary>
    UnknownFormat,

    /// <summary>The value's data key is gone: its project's key was deleted. The secret must be set again.</summary>
    KeyNotFound,

    /// <summary>The value or its data key was changed, or it was asked for under another scope, purpose or context.</summary>
    AuthenticationFailed,

    /// <summary>The data key was wrapped by a master key this process does not have.</summary>
    MasterKeyMissing,
}

/// <summary>
/// A protected value could not be opened, or a data key could not be unwrapped. The message names the reason, the
/// scope, the purpose and the data key ID; it never carries the context, the bytes or the plaintext. Left unhandled,
/// it answers <c>500</c> <c>internal.error</c> with no detail; a consumer maps it to its own answer.
/// </summary>
public sealed class SecretProtectionException : Exception
{
    /// <summary>Creates the exception with reason <see cref="SecretFailure.UnknownFormat"/>.</summary>
    public SecretProtectionException()
        : this(SecretFailure.UnknownFormat, "A secret could not be opened.")
    {
    }

    /// <summary>Creates the exception with reason <see cref="SecretFailure.UnknownFormat"/> and a message.</summary>
    public SecretProtectionException(string message)
        : this(SecretFailure.UnknownFormat, message)
    {
    }

    /// <summary>Creates the exception with reason <see cref="SecretFailure.UnknownFormat"/>, a message and a cause.</summary>
    public SecretProtectionException(string message, Exception innerException)
        : base(message, innerException)
    {
        Reason = SecretFailure.UnknownFormat;
    }

    /// <summary>Creates the exception with a reason and a message.</summary>
    public SecretProtectionException(SecretFailure reason, string message)
        : base(message)
    {
        Reason = reason;
    }

    /// <summary>Why the secret could not be opened.</summary>
    public SecretFailure Reason { get; }

    internal static SecretProtectionException For(SecretFailure reason, SecretScope scope, string? purpose, Guid? dataKeyId) =>
        new(reason, $"The secret could not be opened: {Describe(reason)} (scope {scope}, purpose {purpose ?? "-"}, data key {dataKeyId?.ToString("D") ?? "-"}).");

    internal static string Describe(SecretFailure reason) => reason switch
    {
        SecretFailure.UnknownFormat => "unknown_format",
        SecretFailure.KeyNotFound => "key_not_found",
        SecretFailure.AuthenticationFailed => "authentication_failed",
        _ => "master_key_missing",
    };
}
