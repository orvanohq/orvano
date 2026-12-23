using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Outbound;

namespace Orvano.Modules.Webhooks.Delivery;

/// <summary>
/// The outbound rule webhooks use (spec 0057, AC-13), built once from <c>Webhooks:AllowPrivateRanges</c> and this
/// server's own addresses, with the <c>Webhooks:AllowHttp</c> switch. Logs a warning for each allowed range that
/// covers loopback or link local addresses.
/// </summary>
internal sealed partial class WebhookGuard
{
    public WebhookGuard(IOptions<WebhooksOptions> options, OwnAddresses own, ILogger<WebhookGuard> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        Own = own;
        Rule = new OutboundAddressRule(OutboundAddressRule.ParseRanges(options.Value.AllowPrivateRanges));
        StrictRule = OutboundAddressRule.Strict;
        AllowHttp = options.Value.AllowHttp;
        foreach (var range in Rule.SensitiveAllowances())
        {
            LogSensitive(logger, range.ToString());
        }
    }

    /// <summary>
    /// A guard over a given rule, for tests. <paramref name="strictRule"/> decides which answers are kept (spec 0058,
    /// AC-7); left out, <see cref="OutboundAddressRule.Strict"/>.
    /// </summary>
    public WebhookGuard(OutboundAddressRule rule, bool allowHttp, OutboundAddressRule? strictRule = null)
    {
        Rule = rule;
        StrictRule = strictRule ?? OutboundAddressRule.Strict;
        AllowHttp = allowHttp;
    }

    /// <summary>Which addresses a webhook may reach.</summary>
    public OutboundAddressRule Rule { get; }

    /// <summary>The server's own addresses, which both rules refuse too (spec 0101, AC-3); none in a test's guard.</summary>
    public OwnAddresses? Own { get; }

    /// <summary>The same rule with no range lifted: an answer from an address it refuses is withheld from the log (spec 0058, AC-7).</summary>
    public OutboundAddressRule StrictRule { get; }

    /// <summary>
    /// Whether the answer of a request connected to <paramref name="address"/> must stay out of the log: the address is
    /// reachable only because <c>Webhooks:AllowPrivateRanges</c> lifts it, or unknown.
    /// </summary>
    public bool Withholds(IPAddress? address) => address is null || !StrictRule.IsAllowed(address, Own?.Known);

    /// <summary>Whether <c>http</c> URLs are accepted.</summary>
    public bool AllowHttp { get; }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Webhooks:AllowPrivateRanges lets webhooks reach {Range}, which covers loopback or link local addresses")]
    private static partial void LogSensitive(ILogger logger, string range);
}
