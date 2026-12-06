using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;

namespace Orvano.Modules.Email;

/// <summary>The <c>Email</c> settings (spec 0017, "Configuration required"), validated at startup.</summary>
internal sealed class EmailOptions
{
    public const string Section = "Email";

    /// <summary>The <c>Email:Smtp</c> settings.</summary>
    public SmtpOptions Smtp { get; set; } = new();

    /// <summary>The <c>Email:Send</c> settings.</summary>
    public SendOptions Send { get; set; } = new();

    /// <summary>The <c>Email:Messages</c> settings.</summary>
    public MessagesOptions Messages { get; set; } = new();
}

/// <summary>The <c>Email:Smtp</c> settings.</summary>
internal sealed class SmtpOptions
{
    /// <summary>How long one whole send may take, connect to quit: 5 to 55 seconds, default 30.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>The <c>Email:Send</c> settings.</summary>
internal sealed class SendOptions
{
    /// <summary>How many SMTP attempts one auth email gets before it is marked failed: 1 to 20, default 8.</summary>
    public int MaxAttempts { get; set; } = 8;
}

/// <summary>The <c>Email:Messages</c> settings.</summary>
internal sealed class MessagesOptions
{
    /// <summary>How long a record of an auth email is kept: 1 to 365 days, default 30.</summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(30);
}

/// <summary>
/// Checks the <c>Email</c> settings, and that a test send cannot outlive the idempotency claim (a repeated request
/// could take the claim over and send twice otherwise).
/// </summary>
internal sealed class EmailOptionsValidator(IOptions<ApiOptions> api) : IValidateOptions<EmailOptions>
{
    public ValidateOptionsResult Validate(string? name, EmailOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        if (options.Smtp.Timeout < TimeSpan.FromSeconds(5) || options.Smtp.Timeout > TimeSpan.FromSeconds(55))
        {
            errors.Add("The setting Email:Smtp:Timeout must be between 00:00:05 and 00:00:55.");
        }
        else if (options.Smtp.Timeout >= api.Value.Idempotency.ClaimLock)
        {
            errors.Add("The setting Email:Smtp:Timeout must be shorter than Api:Idempotency:ClaimLock.");
        }

        if (options.Send.MaxAttempts is < 1 or > 20)
        {
            errors.Add("The setting Email:Send:MaxAttempts must be between 1 and 20.");
        }

        if (options.Messages.Retention < TimeSpan.FromDays(1) || options.Messages.Retention > TimeSpan.FromDays(365))
        {
            errors.Add("The setting Email:Messages:Retention must be between 1.00:00:00 and 365.00:00:00.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
