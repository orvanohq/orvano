using Orvano.Wire.Events;

namespace Orvano.Modules.Sites.Domains;

/// <summary>The result names a check records (spec 0083, AC-5).</summary>
internal static class CheckResults
{
    public const string Verified = "verified";

    public const string RecordMissing = "record_missing";

    public const string DnsError = "dns_error";

    public const string HeldElsewhere = "held_elsewhere";
}

/// <summary>The reasons of <c>domain.unverified</c> (spec 0083, AC-6).</summary>
internal static class UnverifiedReasons
{
    public const string RecordMissing = "record_missing";

    public const string ClaimedElsewhere = "claimed_elsewhere";
}

/// <summary>A check's effect on a row: the row after, and the event to write (null for bookkeeping only, a named outbox exception).</summary>
internal sealed record CheckStep(DomainRow After, EventDefinition<DomainChanged>? Event, string? Reason);

/// <summary>
/// The check state machine (spec 0083, AC-5 and AC-6), pure so the unit tests cover every edge: what a DNS answer does to
/// a pending or verified row, the grace, the pending window and every <c>next_check_at</c>.
/// </summary>
internal static class DomainCheckRules
{
    private static readonly TimeSpan Retry = TimeSpan.FromHours(1);

    /// <summary>
    /// The step for <paramref name="answer"/>. <paramref name="heldElsewhere"/> says another project holds the name verified;
    /// it is asked only when the claimant's own record is present (the caller checks the record first).
    /// </summary>
    public static CheckStep Apply(DomainRow row, DnsAnswer answer, bool heldElsewhere, DateTimeOffset now, SiteDomainOptions options)
    {
        var checkedRow = row with { CheckedAt = now };
        switch (answer)
        {
            case DnsAnswer.Present when heldElsewhere:
                return new CheckStep(checkedRow with { CheckResult = CheckResults.HeldElsewhere, NextCheckAt = PendingNext(row, now, options) }, null, null);
            case DnsAnswer.Present when !row.IsVerified:
                var verified = checkedRow with
                {
                    Status = DomainRow.Verified,
                    VerifiedAt = now,
                    FailingSince = null,
                    CheckResult = CheckResults.Verified,
                    NextCheckAt = now.AddHours(options.RecheckHours),
                    UpdatedAt = now,
                };
                return new CheckStep(verified, DomainChanged.Verified, null);
            case DnsAnswer.Present:
                return new CheckStep(checkedRow with { FailingSince = null, CheckResult = CheckResults.Verified, NextCheckAt = now.AddHours(options.RecheckHours) },
                    null, null);
            case DnsAnswer.Missing when !row.IsVerified:
                return new CheckStep(checkedRow with { CheckResult = CheckResults.RecordMissing, NextCheckAt = PendingNext(row, now, options) }, null, null);
            case DnsAnswer.Missing:
                var failingSince = row.FailingSince ?? now;
                if (now - failingSince >= TimeSpan.FromHours(options.GraceHours))
                {
                    return Unverify(checkedRow with { CheckResult = CheckResults.RecordMissing }, now, options, UnverifiedReasons.RecordMissing);
                }

                return new CheckStep(checkedRow with { FailingSince = failingSince, CheckResult = CheckResults.RecordMissing, NextCheckAt = now + Retry }, null, null);
            default:
                var next = row.IsVerified ? now + Retry : PendingNext(row, now, options);
                return new CheckStep(checkedRow with { CheckResult = CheckResults.DnsError, NextCheckAt = next }, null, null);
        }
    }

    /// <summary>A verified row back to pending (record missing past the grace, or released for a claimant), with its new pending window.</summary>
    public static CheckStep Unverify(DomainRow row, DateTimeOffset now, SiteDomainOptions options, string reason)
    {
        var pending = row with { Status = DomainRow.Pending, PendingSince = now, FailingSince = null, UpdatedAt = now };
        return new CheckStep(pending with { NextCheckAt = PendingNext(pending, now, options) }, DomainChanged.Unverified, reason);
    }

    /// <summary>A pending row's next automatic check: every <c>PendingCheckMinutes</c> within <c>PendingCheckHours</c> of <c>pending_since</c>, then none.</summary>
    public static DateTimeOffset? PendingNext(DomainRow row, DateTimeOffset now, SiteDomainOptions options)
    {
        var next = now.AddMinutes(options.PendingCheckMinutes);
        return next <= row.PendingSince.AddHours(options.PendingCheckHours) ? next : null;
    }
}
