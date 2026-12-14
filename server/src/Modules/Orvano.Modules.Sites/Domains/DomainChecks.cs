using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Sites.Persistence;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Sites.Domains;

/// <summary>
/// The check step verify and the check job share (spec 0083, AC-5 and AC-6): the lookup runs first, outside any
/// transaction; the step then applies the answer to the row the caller locked, writes the event and audit row of a status
/// change, and, when another project holds the name, queues that holder's release.
/// </summary>
internal sealed class DomainChecks(IDomainDns dns, IOptions<SitesOptions> options, SitesMetrics metrics, IOutboxWriter outbox, IAuditWriter audit,
    IJobQueue queue, IProjectDirectory projects)
{
    public const string ByVerify = "verify";

    public const string ByJob = "job";

    private const string VerifySavepoint = "domain_verify";

    /// <summary>Asks DNS about <paramref name="row"/>'s record. Never inside a transaction.</summary>
    public Task<DnsAnswer> LookAsync(DomainRow row, CancellationToken cancellationToken) => dns.CheckAsync(row.Name, row.Token, cancellationToken);

    /// <summary>
    /// Applies <paramref name="answer"/> to <paramref name="locked"/> in the caller's transaction (the row is locked and
    /// the project wall set) and answers the row after. A status change writes its event and audit row; recording a check
    /// writes none (a named outbox exception, AC-17).
    /// </summary>
    public async Task<CheckStep> ApplyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, DomainRow locked, DnsAnswer answer,
        OrganizationId? organizationId, string trigger, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var settings = options.Value.Domains;
        Holder? holder = null;
        if (answer == DnsAnswer.Present && !locked.IsVerified)
        {
            holder = await HolderAsync(connection, transaction, locked, cancellationToken).ConfigureAwait(false);
        }

        var step = DomainCheckRules.Apply(locked, answer, holder is not null, now, settings);
        if (step.Event == DomainChanged.Verified)
        {
            await using (var savepoint = SitesSql.Command($"SAVEPOINT {VerifySavepoint}", connection, transaction))
            {
                await savepoint.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            try
            {
                await DomainStore.SetCheckAsync(connection, transaction, step.After, cancellationToken).ConfigureAwait(false);
            }
            catch (PostgresException exception) when (SitesSql.IsUniqueViolation(exception, SitesDbContext.VerifiedIndex))
            {
                // Another project verified the name a moment ago: the index decides, and this claim is held elsewhere.
                await using (var rollback = SitesSql.Command($"ROLLBACK TO SAVEPOINT {VerifySavepoint}", connection, transaction))
                {
                    await rollback.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                holder = await HolderAsync(connection, transaction, locked, cancellationToken).ConfigureAwait(false);
                step = DomainCheckRules.Apply(locked, answer, heldElsewhere: true, now, settings);
                await DomainStore.SetCheckAsync(connection, transaction, step.After, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            await DomainStore.SetCheckAsync(connection, transaction, step.After, cancellationToken).ConfigureAwait(false);
        }

        if (step.Event is { } definition)
        {
            await WriteEventAsync(connection, transaction, definition, organizationId, locked, step.After, step.Reason, now, cancellationToken).ConfigureAwait(false);
        }

        if (step.After.CheckResult == CheckResults.HeldElsewhere && holder is { } h)
        {
            var holderProject = await projects.FindAsync(h.ProjectId, cancellationToken).ConfigureAwait(false);
            await queue.EnqueueAsync(connection, transaction, DomainJobs.Release, new DomainRelease(h.Id, h.ProjectId, locked.Id),
                new EnqueueOptions { DedupeKey = $"sites.domains.release:{h.Id}", OrganizationId = holderProject?.OrganizationId, ProjectId = h.ProjectId },
                cancellationToken).ConfigureAwait(false);
        }

        metrics.DomainCheck(trigger, step.After.CheckResult ?? CheckResults.DnsError);
        return step;
    }

    /// <summary>Writes a domain event and its audit row with the same action and time.</summary>
    public async Task WriteEventAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EventDefinition<DomainChanged> definition,
        OrganizationId? organizationId, DomainRow? before, DomainRow? after, string? reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var subject = after ?? before ?? throw new ArgumentException("A domain event needs a row.", nameof(after));
        await outbox.WriteAsync(connection, transaction, definition, organizationId, subject.ProjectId, null, subject.Changed(reason), now, cancellationToken)
            .ConfigureAwait(false);
        IReadOnlyList<(string, object?)>? afterFields = after is null ? null : reason is null ? after.Fields() : [.. after.Fields(), ("reason", reason)];
        await audit.WriteAsync(connection, transaction, new AuditEntry(definition.Type, "domain", subject.Id.ToString(), AuditDiff.Of(before?.Fields(), afterFields),
            organizationId, subject.ProjectId, now), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<Holder?> HolderAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, DomainRow claimant, CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command("SELECT id, project_id FROM sites.holder_of($1)", connection, transaction, SitesSql.Text(claimant.Name));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var id = DomainId.From(reader.GetGuid(0));
        return id == claimant.Id ? null : new Holder(id, ProjectId.From(reader.GetGuid(1)));
    }

    private sealed record Holder(DomainId Id, ProjectId ProjectId);
}
