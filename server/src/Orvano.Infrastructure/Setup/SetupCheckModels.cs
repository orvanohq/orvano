using Orvano.Contracts;

namespace Orvano.Infrastructure.Setup;

/// <summary>The answer of <c>setup.get_checks</c> (spec 0091, AC-1).</summary>
/// <param name="CheckedAt">When the run finished.</param>
/// <param name="Required">How many checks are required.</param>
/// <param name="Passed">How many of the required checks passed.</param>
/// <param name="Checks">
/// The eight checks, always in this order: domain, https, function_runner, database, admin, smtp, sites_dns, github.
/// </param>
internal sealed record SetupCheckReport(DateTimeOffset CheckedAt, int Required, int Passed, IReadOnlyList<SetupCheckItem> Checks)
{
    public static SetupCheckReport From(SetupCheckRun run)
    {
        var checks = run.Checks.Select(SetupCheckItem.From).ToList();
        return new SetupCheckReport(run.CheckedAt, checks.Count(check => check.Required),
            checks.Count(check => check.Required && check.Status == SetupCheckStatuses.Passed), checks);
    }
}

/// <summary>One setup check.</summary>
/// <param name="Id">
/// domain, https, function_runner, database, admin, smtp, sites_dns or github.
/// </param>
/// <param name="Required">Whether the instance needs it to pass. github never is; domain, https and sites_dns are not when optional.</param>
/// <param name="Status">passed, attention or optional (only a check that is not required).</param>
/// <param name="Reason">A stable code that says why, such as no_records or signed_in; check_failed when the check did not finish.</param>
/// <param name="Detail">One or two sentences that say what was found and what to do.</param>
/// <param name="Records">DNS records to add (name, type, value); empty when there are none.</param>
internal sealed record SetupCheckItem(string Id, bool Required, string Status, string Reason, string Detail, IReadOnlyList<SetupCheckRecord> Records)
{
    public static SetupCheckItem From(SetupCheckResult result) => new(result.Id, result.Required, SetupCheckStatuses.Of(result.Status),
        result.Reason, result.Detail, [.. result.Records.Select(record => new SetupCheckRecord(record.Name, record.Type, record.Value))]);
}

/// <summary>A DNS record to add.</summary>
/// <param name="Name">The record's name, such as *.sites.example.com.</param>
/// <param name="Type">A, AAAA or CNAME.</param>
/// <param name="Value">The address, or the CNAME's target.</param>
internal sealed record SetupCheckRecord(string Name, string Type, string Value);

/// <summary>The wire names of <see cref="SetupCheckStatus"/>.</summary>
internal static class SetupCheckStatuses
{
    public const string Passed = "passed";
    public const string Attention = "attention";
    public const string Optional = "optional";

    public static string Of(SetupCheckStatus status) => status switch
    {
        SetupCheckStatus.Passed => Passed,
        SetupCheckStatus.Attention => Attention,
        _ => Optional,
    };
}
