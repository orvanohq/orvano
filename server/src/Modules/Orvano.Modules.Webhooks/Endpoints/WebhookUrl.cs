using Orvano.Infrastructure.Outbound;
using Orvano.Modules.Webhooks.Delivery;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Webhooks.Endpoints;

/// <summary>The URL rules of a webhook (spec 0057, AC-6, AC-7), on top of <see cref="OutboundUrl"/>.</summary>
internal static class WebhookUrl
{
    /// <summary>The checked URL, or the error and its detail.</summary>
    public static (string? Url, ErrorDefinition? Error, string? Detail) Check(string? text, WebhookGuard guard)
    {
        ArgumentNullException.ThrowIfNull(guard);
        var check = OutboundUrl.Check(text, guard.AllowHttp, guard.Rule, guard.Own?.Known);
        return check.Problem switch
        {
            OutboundUrlProblem.None => (text, null, null),
            OutboundUrlProblem.NotAllowed => (null, WebhooksErrors.UrlNotAllowed, check.Reason),
            _ => (null, WebhooksErrors.UrlInvalid, check.Reason),
        };
    }

    /// <summary>The URL with any query string replaced by <c>?redacted</c>, for events and audit rows (AC-1).</summary>
    public static string Redacted(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        var query = url.IndexOf('?', StringComparison.Ordinal);
        return query < 0 ? url : url[..query] + "?redacted";
    }
}
