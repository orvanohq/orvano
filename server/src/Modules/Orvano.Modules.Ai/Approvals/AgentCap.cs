using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Modules.Ai.AgentTokens;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Ai.Approvals;

/// <summary>Why the agent's cap failed, as a void reason and a sentence, or nothing when it holds.</summary>
internal sealed record AgentCapOutcome(string? VoidReason, string? Detail)
{
    public static AgentCapOutcome Holds { get; } = new(null, null);
}

/// <summary>
/// The agent's live cap at decision time (spec 0061, AC-10): the token still exists, is neither revoked nor expired (the
/// same <see cref="AgentTokenStatuses"/> the agent stage uses), its issuer is still a member of the token's organization
/// with the developer role or higher, and the token still holds the kind's scope. The token row is read in the caller's
/// transaction, under the project wall. A decision that goes on to run the plan holds both rows until it commits (spec
/// 0101, AC-7), so a revoke, a removal or a role change lands wholly before the run or wholly after it. The recheck job
/// runs nothing, so it holds nothing.
/// </summary>
internal sealed class AgentCap(IMembershipDirectory members)
{
    private const string TokenSql = "SELECT revoked_at, expires_at, issued_by, organization_id, scopes FROM ai.agent_tokens WHERE id = $1";

    public async Task<AgentCapOutcome> CheckAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Approval approval, string requiredScope, DateTimeOffset now, bool hold, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(approval);
        DateTimeOffset? revokedAt;
        DateTimeOffset expiresAt;
        AccountId issuedBy;
        OrganizationId organizationId;
        string[] scopes;
        await using (var command = new NpgsqlCommand(hold ? TokenSql + " FOR SHARE" : TokenSql, connection, transaction))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = approval.AgentTokenId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return new AgentCapOutcome(ApprovalVoidReasons.AgentRevoked, $"The agent token {approval.AgentTokenId} no longer exists.");
            }

            revokedAt = reader.IsDBNull(0) ? null : reader.GetFieldValue<DateTimeOffset>(0);
            expiresAt = reader.GetFieldValue<DateTimeOffset>(1);
            issuedBy = AccountId.From(reader.GetGuid(2));
            organizationId = OrganizationId.From(reader.GetGuid(3));
            scopes = reader.GetFieldValue<string[]>(4);
        }

        switch (AgentTokenStatuses.Of(revokedAt, expiresAt, now))
        {
            case AgentTokenStatus.Revoked:
                return new AgentCapOutcome(ApprovalVoidReasons.AgentRevoked, $"The agent token {approval.AgentTokenId} was revoked.");
            case AgentTokenStatus.Expired:
                return new AgentCapOutcome(ApprovalVoidReasons.AgentExpired, $"The agent token {approval.AgentTokenId} expired.");
        }

        var membership = hold
            ? await members.HoldByAccountAsync(connection, transaction, issuedBy, cancellationToken).ConfigureAwait(false)
            : await members.FindByAccountAsync(issuedBy, cancellationToken).ConfigureAwait(false);
        if (membership is null || membership.OrganizationId != organizationId || !ApiRoles.TryParse(membership.Role, out var role))
        {
            return new AgentCapOutcome(ApprovalVoidReasons.IssuerInactive,
                $"The person who issued the agent token {approval.AgentTokenId} is no longer a member of its organization.");
        }

        if (role is not (ApiRole.Developer or ApiRole.Admin))
        {
            return new AgentCapOutcome(ApprovalVoidReasons.IssuerRole,
                $"The person who issued the agent token {approval.AgentTokenId} is now a {role.ToName()}, and a change needs the developer role or higher.");
        }

        return scopes.Contains(requiredScope, StringComparer.Ordinal)
            ? AgentCapOutcome.Holds
            : new AgentCapOutcome(ApprovalVoidReasons.ScopeMissing, $"The agent token {approval.AgentTokenId} does not hold the scope {requiredScope}.");
    }
}
