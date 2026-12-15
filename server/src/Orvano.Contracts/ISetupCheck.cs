namespace Orvano.Contracts;

/// <summary>
/// One module's part of the setup check (spec 0091, AC-2): the live checks of the concepts that module owns, such as the
/// domain, SMTP or the function runner. Register it with <c>AddSetupCheck&lt;T&gt;()</c>; <c>setup.get_checks</c> runs every
/// source at once, each in its own scope under <c>Setup:Checks:TimeoutSeconds</c>, and answers <c>check_failed</c> for
/// the IDs of a source that throws, runs out of time, or answers other IDs than it names.
/// </summary>
public interface ISetupCheck
{
    /// <summary>The IDs this source answers, each one of <see cref="SetupCheckIds.All"/>; together the sources cover every ID once.</summary>
    static abstract IReadOnlyList<string> Ids { get; }

    /// <summary>
    /// Runs the checks live and answers one result per ID in <see cref="Ids"/>. It changes nothing, sends no email, and puts no
    /// secret, DNS answer, address or nonce in a log line.
    /// </summary>
    /// <param name="cancellationToken">Fires when the source's time is up.</param>
    Task<IReadOnlyList<SetupCheckResult>> RunAsync(CancellationToken cancellationToken);
}

/// <summary>How one setup check came out.</summary>
public enum SetupCheckStatus
{
    /// <summary>It works.</summary>
    Passed,

    /// <summary>It needs a fix.</summary>
    Attention,

    /// <summary>It is not needed on this instance; only a check that is not required can be optional.</summary>
    Optional,
}

/// <summary>A DNS record the admin should add (spec 0091, AC-6 and AC-9).</summary>
/// <param name="Name">The record's name, such as <c>*.sites.example.com</c>.</param>
/// <param name="Type"><c>A</c>, <c>AAAA</c> or <c>CNAME</c>.</param>
/// <param name="Value">An address, or the CNAME's target.</param>
public sealed record SetupDnsRecord(string Name, string Type, string Value);

/// <summary>One setup check's result (spec 0091, AC-1).</summary>
/// <param name="Id">One of <see cref="SetupCheckIds.All"/>.</param>
/// <param name="Required">Whether the instance needs it to pass; never true for an optional result.</param>
/// <param name="Status">Passed, attention or optional.</param>
/// <param name="Reason">A stable code from the spec's Reasons table, such as <c>no_records</c>.</param>
/// <param name="Detail">The sentence the console shows, with its values filled in; never a secret.</param>
/// <param name="Records">DNS records to add; empty when there are none.</param>
public sealed record SetupCheckResult(string Id, bool Required, SetupCheckStatus Status, string Reason, string Detail, IReadOnlyList<SetupDnsRecord> Records)
{
    /// <summary>A required check that passed.</summary>
    public static SetupCheckResult Passed(string id, string reason, string detail) => new(id, true, SetupCheckStatus.Passed, reason, detail, []);

    /// <summary>A required check that needs a fix, with any records to add.</summary>
    public static SetupCheckResult Attention(string id, string reason, string detail, IReadOnlyList<SetupDnsRecord>? records = null) =>
        new(id, true, SetupCheckStatus.Attention, reason, detail, records ?? []);

    /// <summary>A check this instance does not need.</summary>
    public static SetupCheckResult Optional(string id, string reason, string detail) => new(id, false, SetupCheckStatus.Optional, reason, detail, []);

    /// <summary>A check that did not finish: <c>attention</c>, reason <c>check_failed</c>, the fixed detail.</summary>
    public static SetupCheckResult Failed(string id) => new(id, id != SetupCheckIds.GitHub, SetupCheckStatus.Attention,
        SetupCheckIds.CheckFailed, SetupCheckIds.CheckFailedDetail, []);
}

/// <summary>The eight setup check IDs, in the order every answer lists them (spec 0091, AC-1).</summary>
public static class SetupCheckIds
{
    /// <summary>The instance's domain reaches this server.</summary>
    public const string Domain = "domain";

    /// <summary>The domain's certificate is trusted.</summary>
    public const string Https = "https";

    /// <summary>orvano-executor and Docker are ready.</summary>
    public const string FunctionRunner = "function_runner";

    /// <summary>The database answers (and, from feature 96, its backups).</summary>
    public const string Database = "database";

    /// <summary>The instance has an admin.</summary>
    public const string Admin = "admin";

    /// <summary>SMTP signs in.</summary>
    public const string Smtp = "smtp";

    /// <summary>Wildcard DNS for sites points here.</summary>
    public const string SitesDns = "sites_dns";

    /// <summary>The optional GitHub App and its webhooks.</summary>
    public const string GitHub = "github";

    /// <summary>The reason of a check that did not finish.</summary>
    public const string CheckFailed = "check_failed";

    /// <summary>The detail of a check that did not finish.</summary>
    public const string CheckFailedDetail = "This check did not finish. Check again in a moment.";

    /// <summary>Every ID, in answer order.</summary>
    public static IReadOnlyList<string> All { get; } = [Domain, Https, FunctionRunner, Database, Admin, Smtp, SitesDns, GitHub];
}
