using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Projects.Members;

/// <summary>A change to a member. Send the new role.</summary>
internal sealed class UpdateMemberRequest
{
    /// <summary>The new role: <c>admin</c>, <c>developer</c> or <c>viewer</c>. Required.</summary>
    public Optional<string> Role { get; init; }
}

/// <summary>
/// <c>PATCH</c> and <c>DELETE /v1/members/{member_id}</c> (spec 0011, "Change role", "Remove"). Both need an admin, and
/// both run under the organization row lock, so two changes that could leave no admin queue instead of both passing.
/// </summary>
internal static partial class ManageMembersEndpoints
{
    private const string LockOrganizations = "SELECT id FROM projects.organizations FOR UPDATE";
    private const string FindMember = "SELECT id, organization_id, account_id, role, created_at, updated_at FROM projects.members WHERE id = $1";
    private const string CountAdmins = "SELECT count(*)::int FROM projects.members WHERE organization_id = $1 AND role = 'admin'";
    private const string UpdateRole = "UPDATE projects.members SET role = $2, updated_at = $3 WHERE id = $1";
    private const string DeleteMember = "DELETE FROM projects.members WHERE id = $1";

    public static void Map(RouteGroupBuilder members)
    {
        members.MapPatch("/{member_id}", UpdateAsync)
            .RequiresRole(ApiRole.Admin)
            .WithName("member.update")
            .WithSummary("Change a member's role. It applies from their next request.")
            .WithErrors(ProjectsErrors.MemberNotFound, ProjectsErrors.LastAdmin, AccessErrors.CsrfFailed);

        members.MapDelete("/{member_id}", RemoveAsync)
            .RequiresRole(ApiRole.Admin)
            .WithName("member.remove")
            .WithSummary("Remove a member: their access ends at once, and their account is deleted.")
            .WithErrors(ProjectsErrors.MemberNotFound, ProjectsErrors.LastAdmin, AccessErrors.CsrfFailed);
    }

    private static async Task<Results<Ok<MemberBody>, ProblemResult>> UpdateAsync(
        [FromRoute(Name = "member_id")] MemberId memberId,
        UpdateMemberRequest request,
        NpgsqlDataSource database,
        IAccountDirectory accounts,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        TimeProvider time,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        if (!request.Role.HasValue || !MemberRoles.TryFromName(request.Role.Value, out var role))
        {
            return PlatformErrors.ValidationFailed.Problem([new FieldError("body", "role", request.Role.HasValue ? "invalid" : "required", "A role is admin, developer or viewer.")]);
        }

        Member member;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await LockAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            if (await FindAsync(connection, transaction, memberId, cancellationToken).ConfigureAwait(false) is not { } found)
            {
                return ProjectsErrors.MemberNotFound.Problem($"No member has the ID {memberId}.");
            }

            member = found;
            var from = member.Role;
            if (member.WouldLeaveNoAdmin(role, await CountAdminsAsync(connection, transaction, member.OrganizationId, cancellationToken).ConfigureAwait(false)))
            {
                return ProjectsErrors.LastAdmin.Problem("This member is the organization's only admin.");
            }

            var now = time.GetUtcNow();
            if (!member.ChangeRole(role, now))
            {
                // The role it holds already: nothing to write, and a retry with the same key answers the same.
                await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await using (var update = new NpgsqlCommand(UpdateRole, connection, transaction))
                {
                    update.Parameters.Add(Uuid(member.Id.Value));
                    update.Parameters.Add(new NpgsqlParameter { Value = role.ToName(), NpgsqlDbType = NpgsqlDbType.Text });
                    update.Parameters.Add(new NpgsqlParameter { Value = now.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz });
                    await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await outbox.WriteAsync(connection, transaction, MemberRoleChanged.Definition, member.OrganizationId, null, null,
                    new MemberRoleChanged(member.Id, member.OrganizationId, member.AccountId, from.ToName(), role.ToName()), now, cancellationToken).ConfigureAwait(false);
                await audit.WriteAsync(connection, transaction, new AuditEntry(MemberRoleChanged.Type, "member", member.Id.ToString(),
                    MemberDiffs.RoleChange(from.ToName(), role.ToName()), member.OrganizationId, null, now), cancellationToken).ConfigureAwait(false);
                await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
                if (!dryRun.Active)
                {
                    var logger = loggers.CreateLogger(typeof(ManageMembersEndpoints));
                    LogRoleChanged(logger, member.Id);
                }
            }
        }

        var person = await accounts.GetAsync(member.AccountId, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(new MemberBody(member.Id, member.AccountId, person?.Email, person?.Name, member.Role.ToName(), member.CreatedAt, member.UpdatedAt, person?.LastSeenAt));
    }

    private static async Task<Results<NoContent, ProblemResult>> RemoveAsync(
        [FromRoute(Name = "member_id")] MemberId memberId,
        NpgsqlDataSource database,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        TimeProvider time,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LockAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (await FindAsync(connection, transaction, memberId, cancellationToken).ConfigureAwait(false) is not { } member)
        {
            return ProjectsErrors.MemberNotFound.Problem($"No member has the ID {memberId}.");
        }

        if (member.WouldLeaveNoAdmin(null, await CountAdminsAsync(connection, transaction, member.OrganizationId, cancellationToken).ConfigureAwait(false)))
        {
            return ProjectsErrors.LastAdmin.Problem("This member is the organization's only admin.");
        }

        var now = time.GetUtcNow();
        await WriteRemovalAsync(connection, transaction, outbox, audit, member, now, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            var logger = loggers.CreateLogger(typeof(ManageMembersEndpoints));
            LogRemoved(logger, member.Id);
        }

        return ApiResults.NoContent();
    }

    /// <summary>Deletes the member row and writes <c>member.removed</c> with its audit row, in the caller's transaction.</summary>
    public static async Task WriteRemovalAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IOutboxWriter outbox, IAuditWriter audit, Member member, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(member);
        await using (var delete = new NpgsqlCommand(DeleteMember, connection, transaction))
        {
            delete.Parameters.Add(Uuid(member.Id.Value));
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await outbox.WriteAsync(connection, transaction, MemberRemoved.Definition, member.OrganizationId, null, null,
            new MemberRemoved(member.Id, member.OrganizationId, member.AccountId, member.Role.ToName()), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(MemberRemoved.Type, "member", member.Id.ToString(),
            MemberDiffs.Before(member.AccountId, member.Role.ToName()), member.OrganizationId, null, now), cancellationToken).ConfigureAwait(false);
    }

    private static async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await LockWait.BoundAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(LockOrganizations, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<Member?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, MemberId memberId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(FindMember, connection, transaction);
        command.Parameters.Add(Uuid(memberId.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? Member.FromDatabase(MemberId.From(reader.GetGuid(0)), OrganizationId.From(reader.GetGuid(1)), AccountId.From(reader.GetGuid(2)),
                MemberRoles.FromName(reader.GetString(3)), reader.GetFieldValue<DateTimeOffset>(4), reader.GetFieldValue<DateTimeOffset>(5))
            : null;
    }

    private static async Task<int> CountAdminsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, OrganizationId organizationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(CountAdmins, connection, transaction);
        command.Parameters.Add(Uuid(organizationId.Value));
        return (int)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    private static NpgsqlParameter Uuid(Guid value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Uuid };

    [LoggerMessage(Level = LogLevel.Information, Message = "Changed the role of the member {MemberId}")]
    private static partial void LogRoleChanged(ILogger logger, MemberId memberId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed the member {MemberId}; their account is deleted next")]
    private static partial void LogRemoved(ILogger logger, MemberId memberId);
}
