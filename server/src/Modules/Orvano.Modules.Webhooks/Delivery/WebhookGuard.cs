using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Outbound;

namespace Orvano.Modules.Webhooks.Delivery;

/// <summary>
/// The outbound rule webhooks use (spec 0057, AC-13), built once from <c>Webhooks:AllowPrivateRanges</c> and this
/// machine's own addresses, with the <c>Webhooks:AllowHttp</c> switch. Logs a warning for each allowed range that
/// covers loopback or link local addresses.
/// </summary>
internal sealed partial class WebhookGuard
{
    public WebhookGuard(IOptions<WebhooksOptions> options, ILogger<WebhookGuard> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        Rule = new OutboundAddressRule(OutboundAddressRule.ParseRanges(options.Value.AllowPrivateRanges), OutboundAddressRule.LocalAddresses());
        AllowHttp = options.Value.AllowHttp;
        foreach (var range in Rule.SensitiveAllowances())
        {
            LogSensitive(logger, range.ToString());
        }
    }

    /// <summary>A guard over a given rule, for tests.</summary>
    public WebhookGuard(OutboundAddressRule rule, bool allowHttp)
    {
        Rule = rule;
        AllowHttp = allowHttp;
    }

    /// <summary>Which addresses a webhook may reach.</summary>
    public OutboundAddressRule Rule { get; }

    /// <summary>Whether <c>http</c> URLs are accepted.</summary>
    public bool AllowHttp { get; }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Webhooks:AllowPrivateRanges lets webhooks reach {Range}, which covers loopback or link local addresses")]
    private static partial void LogSensitive(ILogger logger, string range);
}
