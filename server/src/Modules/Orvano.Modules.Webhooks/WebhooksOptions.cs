using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Outbound;

namespace Orvano.Modules.Webhooks;

/// <summary>The <c>Webhooks</c> settings (spec 0057, "Configuration required"), validated at startup.</summary>
internal sealed class WebhooksOptions
{
    public const string Section = "Webhooks";

    /// <summary>How many endpoints one project may hold: 1 to 1,000, default 20.</summary>
    public int MaxPerProject { get; set; } = 20;

    /// <summary>How long one request may take, connect to the answer's headers: 1 to 30 seconds, default 10.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The largest body sent, in UTF-8 bytes, before the short form: 64 KiB to 1 MiB, default 256 KiB.</summary>
    public int MaxBodyBytes { get; set; } = 256 * 1024;

    /// <summary>How long an old secret keeps signing after a rotation when the call names no grace: 0 to <see cref="MaxRotationGrace"/>, default 24 hours.</summary>
    public TimeSpan RotationGrace { get; set; } = TimeSpan.FromHours(24);

    /// <summary>The longest grace a rotation may ask for: up to 7 days, default 7 days.</summary>
    public TimeSpan MaxRotationGrace { get; set; } = TimeSpan.FromDays(7);

    /// <summary>How many open (<c>pending</c> or <c>retrying</c>) messages one endpoint may hold before new ones fail with <c>backlog</c>: 10 to 100,000, default 1,000.</summary>
    public int MaxPendingPerEndpoint { get; set; } = 1_000;

    /// <summary>
    /// Whether <c>http</c> URLs are accepted. Default off. Only with a loopback <c>Api:PublicUrl</c> or with
    /// <see cref="AllowPrivateRanges"/> set (spec 0101, AC-13): plain <c>http</c> is for a receiver on this machine or
    /// your own network, never for tenant data over the internet.
    /// </summary>
    public bool AllowHttp { get; set; }

    /// <summary>
    /// One comma separated list of CIDR ranges requests may reach although the rule denies them, such as
    /// <c>10.0.0.0/8</c>. Default empty. The metadata addresses stay refused whatever it holds.
    /// </summary>
    public string AllowPrivateRanges { get; set; } = "";

    /// <summary>The <c>Webhooks:Messages</c> settings.</summary>
    public WebhookMessagesOptions Messages { get; set; } = new();

    /// <summary>
    /// How long an endpoint may fail with no success before a failed message turns it off (spec 0058, AC-13): 1 to 30
    /// days, default 5.
    /// </summary>
    public TimeSpan DisableAfter { get; set; } = TimeSpan.FromDays(5);
}

/// <summary>The <c>Webhooks:Messages</c> settings.</summary>
internal sealed class WebhookMessagesOptions
{
    /// <summary>How long a message is kept: 1 to 30 days, default 7.</summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(7);
}

/// <summary>Checks the <c>Webhooks</c> settings; each error names its setting.</summary>
internal sealed class WebhooksOptionsValidator(IOptions<PublicUrlOptions> publicUrl) : IValidateOptions<WebhooksOptions>
{
    public ValidateOptionsResult Validate(string? name, WebhooksOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        if (options.MaxPerProject is < 1 or > 1_000)
        {
            errors.Add("The setting Webhooks:MaxPerProject must be between 1 and 1000.");
        }

        if (options.Timeout < TimeSpan.FromSeconds(1) || options.Timeout > TimeSpan.FromSeconds(30))
        {
            errors.Add("The setting Webhooks:Timeout must be between 00:00:01 and 00:00:30.");
        }

        if (options.MaxBodyBytes is < 64 * 1024 or > 1024 * 1024)
        {
            errors.Add("The setting Webhooks:MaxBodyBytes must be between 65536 and 1048576.");
        }

        if (options.MaxRotationGrace < TimeSpan.Zero || options.MaxRotationGrace > TimeSpan.FromDays(7))
        {
            errors.Add("The setting Webhooks:MaxRotationGrace must be between 00:00:00 and 7.00:00:00.");
        }

        if (options.RotationGrace < TimeSpan.Zero || options.RotationGrace > options.MaxRotationGrace)
        {
            errors.Add("The setting Webhooks:RotationGrace must be between 00:00:00 and Webhooks:MaxRotationGrace.");
        }

        if (options.MaxPendingPerEndpoint is < 10 or > 100_000)
        {
            errors.Add("The setting Webhooks:MaxPendingPerEndpoint must be between 10 and 100000.");
        }

        if (options.Messages.Retention < TimeSpan.FromDays(1) || options.Messages.Retention > TimeSpan.FromDays(30))
        {
            errors.Add("The setting Webhooks:Messages:Retention must be between 1.00:00:00 and 30.00:00:00.");
        }

        if (options.DisableAfter < TimeSpan.FromDays(1) || options.DisableAfter > TimeSpan.FromDays(30))
        {
            errors.Add("The setting Webhooks:DisableAfter must be between 1.00:00:00 and 30.00:00:00.");
        }

        try
        {
            _ = OutboundAddressRule.ParseRanges(options.AllowPrivateRanges);
        }
        catch (FormatException exception)
        {
            errors.Add($"The setting Webhooks:AllowPrivateRanges holds {exception.Message}");
        }

        if (options.AllowHttp && string.IsNullOrWhiteSpace(options.AllowPrivateRanges) && !PublicUrl.IsLoopback(publicUrl.Value.PublicUrl))
        {
            errors.Add($"The setting Webhooks:AllowHttp may be true only when {PublicUrlOptions.Setting} is a loopback address, such as http://localhost:8080, or Webhooks:AllowPrivateRanges names your own network.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
