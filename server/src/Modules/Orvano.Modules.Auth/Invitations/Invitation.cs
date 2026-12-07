using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using Orvano.Infrastructure.Api.Access;
using Orvano.Modules.Auth.Domain;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Invitations;

/// <summary>
/// An invitation to join the organization with a role (spec 0011, "Data model"). At most one per normalized email; the
/// database keeps only the SHA-256 of its token. Inviting the same email again renews this row (same ID, new token).
/// Accept and revoke delete it; an expired one stays listed until the trim job removes it 30 days later.
/// </summary>
internal sealed class Invitation
{
    private Invitation(InvitationId id, string email, string emailNormalized, ApiRole role, byte[] tokenHash, AccountId? invitedBy, DateTimeOffset createdAt, DateTimeOffset updatedAt, DateTimeOffset expiresAt)
    {
        Id = id;
        Email = email;
        EmailNormalized = emailNormalized;
        Role = role;
        TokenHash = tokenHash;
        InvitedBy = invitedBy;
        CreatedAt = createdAt;
        UpdatedAt = updatedAt;
        ExpiresAt = expiresAt;
    }

    public InvitationId Id { get; private set; }

    /// <summary>The email as the admin typed it, trimmed.</summary>
    public string Email { get; private set; }

    public string EmailNormalized { get; private set; }

    public ApiRole Role { get; private set; }

    public byte[] TokenHash { get; private set; }

    /// <summary>The admin who invited, or <see langword="null"/> once their account is gone.</summary>
    public AccountId? InvitedBy { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public DateTimeOffset ExpiresAt { get; private set; }

    /// <summary>The invite email of the current link (spec 0024), or <see langword="null"/> when none was queued for it.</summary>
    public EmailId? EmailId { get; private set; }

    public static Invitation Create(AccountEmail email, ApiRole role, byte[] tokenHash, AccountId? invitedBy, DateTimeOffset now, TimeSpan lifetime)
    {
        ArgumentNullException.ThrowIfNull(email);
        return new Invitation(InvitationId.New(), email.Value, email.Normalized, role, tokenHash, invitedBy, now, now, now + lifetime);
    }

    /// <summary>The same email invited again: a new token, role, inviter and expiry. The old link stops working.</summary>
    public void Renew(AccountEmail email, ApiRole role, byte[] tokenHash, AccountId? invitedBy, DateTimeOffset now, TimeSpan lifetime)
    {
        ArgumentNullException.ThrowIfNull(email);
        Email = email.Value;
        Role = role;
        TokenHash = tokenHash;
        InvitedBy = invitedBy;
        UpdatedAt = now;
        ExpiresAt = now + lifetime;
    }

    /// <summary>Records the email queued for the current link, or that none was; an older link's email is never shown.</summary>
    public void Emailed(EmailId? emailId) => EmailId = emailId;

    public bool IsExpired(DateTimeOffset now) => ExpiresAt <= now;
}

/// <summary>A new invite token: the text that goes in the link, and the hash the database keeps.</summary>
internal sealed record NewInvitationToken(string Text, byte[] Hash);

/// <summary>
/// Invite tokens (spec 0011, "Tokens and formats"): 32 random bytes in base64url without padding (43 characters),
/// stored as <c>SHA256(raw bytes)</c> and looked up by that hash.
/// </summary>
internal static class InvitationTokens
{
    public const int TokenBytes = 32;
    public const int TokenLength = 43;

    public static NewInvitationToken Create()
    {
        var raw = RandomNumberGenerator.GetBytes(TokenBytes);
        try
        {
            return new NewInvitationToken(WebEncoders.Base64UrlEncode(raw), SHA256.HashData(raw));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }
    }

    /// <summary>The hash of a token, or <see langword="null"/> when the text is not 43 base64url characters.</summary>
    public static byte[]? HashOf(string? text)
    {
        if (text is not { Length: TokenLength } || !text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            return null;
        }

        try
        {
            var raw = WebEncoders.Base64UrlDecode(text);
            try
            {
                return raw.Length == TokenBytes ? SHA256.HashData(raw) : null;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(raw);
            }
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
