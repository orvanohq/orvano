using Orvano.Modules.Usage.Persistence;

namespace Orvano.Modules.Usage.Reading;

/// <summary>
/// The health rule (spec 0084, AC-8), computed on every read and never stored: failing webhooks and failing domains from
/// the last measure, and the error rate over the current and the previous hour bucket when there were enough requests.
/// </summary>
internal static class HealthRule
{
    public const string Healthy = "healthy";
    public const string Attention = "attention";

    public const string FailingWebhooks = "failing_webhooks";
    public const string FailingDomains = "failing_domains";
    public const string ErrorRate = "error_rate";

    /// <summary>Applies the rule to a measured row (null before the first measure) and the last two buckets' counts.</summary>
    public static ProjectHealth Evaluate(UsageGauge? gauge, long recentRequests, long recentErrors, UsageHealthOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var issues = new List<HealthIssue>();
        if (gauge is { FailingWebhooks: > 0 })
        {
            issues.Add(new HealthIssue(FailingWebhooks, gauge.FailingWebhooks, null));
        }

        if (gauge is { FailingDomains: > 0 })
        {
            issues.Add(new HealthIssue(FailingDomains, gauge.FailingDomains, null));
        }

        if (recentRequests >= options.MinRequests && recentErrors >= options.ErrorRate * recentRequests)
        {
            issues.Add(new HealthIssue(ErrorRate, recentErrors, recentRequests));
        }

        return new ProjectHealth(issues.Count == 0 ? Healthy : Attention, issues);
    }
}
