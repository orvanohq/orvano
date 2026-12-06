using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Secrets;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Email.Smtp;

/// <summary>
/// The instance's one SMTP setting (spec 0017, "Data model"). <see cref="ProtectedPassword"/> is <c>ISecretProtector</c>
/// output; the password itself is opened only for one send.
/// </summary>
internal sealed record SmtpSettings(
    string Host,
    int Port,
    SmtpSecurity Security,
    string? Username,
    byte[]? ProtectedPassword,
    string FromAddress,
    string? FromName,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public const string PasswordPurpose = "email.smtp.password";

    public const string PasswordContext = "smtp";

    public bool HasPassword => ProtectedPassword is not null;

    /// <summary>The fields the audit row compares: never the password, only whether one is saved.</summary>
    public IReadOnlyList<(string Name, object? Value)> AuditFields() =>
    [
        ("host", Host), ("port", Port), ("security", Security.ToName()), ("username", Username),
        ("from_address", FromAddress), ("from_name", FromName), ("has_password", HasPassword),
    ];
}

/// <summary>What a save does to the saved password.</summary>
internal enum PasswordChange
{
    Keep,
    Remove,
    Replace,
}

/// <summary>
/// The settings a <c>PATCH</c> asks for, checked as a whole (spec 0017, AC-1 and AC-2). <c>Changed</c> names the fields
/// whose value differs from the saved one (a new password always counts).
/// </summary>
internal sealed record SmtpSettingsDraft(
    string Host,
    int Port,
    SmtpSecurity Security,
    string? Username,
    PasswordChange Password,
    SecretValue? NewPassword,
    string FromAddress,
    string? FromName,
    IReadOnlyList<string> Changed);

/// <summary>A change to the instance's SMTP settings. Send only the fields to change; the first save needs four.</summary>
internal sealed class UpdateSmtpSettingsRequest
{
    /// <summary>The SMTP server: a DNS name or an IP address, with no scheme, path or port. Required on the first save.</summary>
    public Optional<string?> Host { get; init; }

    /// <summary>The port, 1 to 65,535 (usually 587 for <c>starttls</c>, 465 for <c>tls</c>). Required on the first save.</summary>
    public Optional<int?> Port { get; init; }

    /// <summary><c>none</c>, <c>starttls</c> or <c>tls</c>. Required on the first save.</summary>
    public Optional<string?> Security { get; init; }

    /// <summary>The username to sign in with, 1 to 256 characters, or <see langword="null"/> to send without signing in. Saved together with a password.</summary>
    public Optional<string?> Username { get; init; }

    /// <summary>The password, 1 to 1,024 characters: leave it out to keep the saved one, <see langword="null"/> to remove it. Never returned.</summary>
    public Optional<SecretValue?> Password { get; init; }

    /// <summary>The address every email is sent from. Required on the first save.</summary>
    public Optional<string?> FromAddress { get; init; }

    /// <summary>The sender name of the test email and of console emails, 1 to 100 characters, or <see langword="null"/> for the address alone.</summary>
    public Optional<string?> FromName { get; init; }

    public bool IsEmpty() =>
        !Host.HasValue && !Port.HasValue && !Security.HasValue && !Username.HasValue && !Password.HasValue && !FromAddress.HasValue && !FromName.HasValue;
}

internal static class SmtpSettingsRules
{
    public const int MaxPasswordLength = 1024;

    /// <summary>
    /// Applies <paramref name="request"/> to <paramref name="current"/> (or to nothing on the first save) and checks the
    /// result as a whole. Returns the draft, or adds one error per bad field.
    /// </summary>
    public static SmtpSettingsDraft? Apply(SmtpSettings? current, UpdateSmtpSettingsRequest request, List<FieldError> errors)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(errors);
        if (request.IsEmpty())
        {
            errors.Add(new FieldError("body", "body", "required", "Send at least one field."));
            return null;
        }

        var host = current?.Host;
        if (request.Host.HasValue)
        {
            if (request.Host.Value is null)
            {
                errors.Add(Required("host", "SMTP settings need a host; leave the field out to keep it."));
            }
            else if (!SmtpHost.TryCheck(request.Host.Value, out var checkedHost, out var reason))
            {
                errors.Add(new FieldError("body", "host", "invalid_format", reason));
            }
            else
            {
                host = checkedHost;
            }
        }
        else if (current is null)
        {
            errors.Add(Required("host", "The first save needs a host."));
        }

        int? port = current?.Port;
        if (request.Port.HasValue)
        {
            if (request.Port.Value is not { } value)
            {
                errors.Add(Required("port", "SMTP settings need a port; leave the field out to keep it."));
            }
            else if (value is < 1 or > 65_535)
            {
                errors.Add(new FieldError("body", "port", "out_of_range", "A port is 1 to 65,535."));
            }
            else
            {
                port = value;
            }
        }
        else if (current is null)
        {
            errors.Add(Required("port", "The first save needs a port."));
        }

        SmtpSecurity? security = current?.Security;
        if (request.Security.HasValue)
        {
            if (request.Security.Value is null)
            {
                errors.Add(Required("security", "SMTP settings need a security mode; leave the field out to keep it."));
            }
            else if (!SmtpSecurities.TryParse(request.Security.Value, out var parsed))
            {
                errors.Add(new FieldError("body", "security", "invalid", "Security is none, starttls or tls."));
            }
            else
            {
                security = parsed;
            }
        }
        else if (current is null)
        {
            errors.Add(Required("security", "The first save needs a security mode."));
        }

        var username = current?.Username;
        if (request.Username.HasValue)
        {
            if (request.Username.Value is null)
            {
                username = null;
            }
            else if (!PlainText.TryCheck(request.Username.Value, 256, "A username", out var checkedName, out var reason))
            {
                errors.Add(new FieldError("body", "username", "invalid", reason));
            }
            else
            {
                username = checkedName;
            }
        }

        var passwordChange = PasswordChange.Keep;
        SecretValue? newPassword = null;
        if (request.Password.HasValue)
        {
            if (request.Password.Value is null)
            {
                passwordChange = PasswordChange.Remove;
            }
            else if (request.Password.Value.Reveal().Length > MaxPasswordLength)
            {
                errors.Add(new FieldError("body", "password", "too_long", $"A password is 1 to {MaxPasswordLength} characters."));
            }
            else
            {
                passwordChange = PasswordChange.Replace;
                newPassword = request.Password.Value;
            }
        }

        var fromAddress = current?.FromAddress;
        if (request.FromAddress.HasValue)
        {
            if (request.FromAddress.Value is null)
            {
                errors.Add(Required("from_address", "SMTP settings need a from address; leave the field out to keep it."));
            }
            else if (!EmailAddressRule.TryCheck(request.FromAddress.Value, out var address, out var reason))
            {
                errors.Add(new FieldError("body", "from_address", "invalid_format", reason));
            }
            else
            {
                fromAddress = address;
            }
        }
        else if (current is null)
        {
            errors.Add(Required("from_address", "The first save needs a from address."));
        }

        var fromName = current?.FromName;
        if (request.FromName.HasValue)
        {
            if (request.FromName.Value is null)
            {
                fromName = null;
            }
            else if (!PlainText.TryCheck(request.FromName.Value, 100, "A sender name", out var checkedName, out var reason))
            {
                errors.Add(new FieldError("body", "from_name", "invalid", reason));
            }
            else
            {
                fromName = checkedName;
            }
        }

        if (errors.Count > 0)
        {
            return null;
        }

        // The result as a whole: credentials come as a pair, and never over a connection with no encryption.
        var hasPassword = passwordChange switch
        {
            PasswordChange.Replace => true,
            PasswordChange.Remove => false,
            _ => current?.HasPassword ?? false,
        };
        if (username is not null && !hasPassword)
        {
            errors.Add(new FieldError("body", "username", "password_required", "A username is saved together with a password: send a password, or remove the username too."));
        }
        else if (username is null && hasPassword)
        {
            errors.Add(new FieldError("body", "password", "username_required", "A password is saved together with a username: send a username, or remove the password too."));
        }
        else if (security == SmtpSecurity.None && username is not null)
        {
            errors.Add(new FieldError("body", "security", "credentials_need_tls",
                "With security none the username and password would cross the network in clear. Choose starttls or tls, or remove the credentials."));
        }

        if (errors.Count > 0)
        {
            return null;
        }

        var changed = new List<string>();
        void Note(string field, bool differs)
        {
            if (differs)
            {
                changed.Add(field);
            }
        }

        Note("host", current?.Host != host);
        Note("port", current?.Port != port);
        Note("security", current?.Security != security);
        Note("username", current?.Username != username);
        Note("password", passwordChange == PasswordChange.Replace || (passwordChange == PasswordChange.Remove && current?.HasPassword == true));
        Note("from_address", current?.FromAddress != fromAddress);
        Note("from_name", current?.FromName != fromName);
        return new SmtpSettingsDraft(host!, port!.Value, security!.Value, username, passwordChange, newPassword, fromAddress!, fromName, changed);
    }

    private static FieldError Required(string field, string detail) => new("body", field, "required", detail);
}
