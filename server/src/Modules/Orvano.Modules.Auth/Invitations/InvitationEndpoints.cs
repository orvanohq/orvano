using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Core;
using Orvano.Modules.Auth.Domain;
using Orvano.Modules.Auth.Persistence;
using Orvano.Modules.Auth.Sessions;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Auth.Invitations;

/// <summary>An invitation to make: who, and with which role.</summary>
internal sealed class CreateInvitationRequest
{
    /// <summary>The email to invite: 3 to 254 characters with one @.</summary>
    [Required]
    public required string Email { get; init; }

    /// <summary><c>admin</c>, <c>developer</c> or <c>viewer</c>.</summary>
    [Required]
    public required string Role { get; init; }
}

/// <summary>Who made an invitation.</summary>
/// <param name="AccountId">The inviting admin's account.</param>
/// <param name="Name">Their name.</param>
internal sealed record InvitationInviter(AccountId AccountId, string Name);

/// <summary>An invitation, pending or expired.</summary>
/// <param name="Id">The invitation.</param>
/// <param name="Email">The invited email, as typed.</param>
/// <param name="Role">The role it grants: <c>admin</c>, <c>developer</c> or <c>viewer</c>.</param>
/// <param name="InvitedBy">The admin who invited, or <see langword="null"/> once their account is gone.</param>
/// <param name="CreatedAt">When the email was first invited.</param>
/// <param name="UpdatedAt">When the invitation last changed (a new link replaces the old one).</param>
/// <param name="ExpiresAt">When its link stops working.</param>
/// <param name="Expired">Whether <c>expires_at</c> has passed.</param>
internal sealed record InvitationBody(InvitationId Id, string Email, string Role, InvitationInviter? InvitedBy, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset ExpiresAt, bool Expired);

/// <summary>A new invitation, with its link. The link is shown only here, once.</summary>
/// <param name="Id">The invitation.</param>
/// <param name="Email">The invited email, as typed.</param>
/// <param name="Role">The role it grants.</param>
/// <param name="InvitedBy">The admin who invited.</param>
/// <param name="CreatedAt">When the email was first invited.</param>
/// <param name="UpdatedAt">When the invitation last changed.</param>
/// <param name="ExpiresAt">When its link stops working.</param>
/// <param name="Expired">Always <see langword="false"/> for a new invitation.</param>
/// <param name="Token">The invite token, shown once. <see langword="null"/> in a dry run.</param>
/// <param name="AcceptUrl">The link to share: <c>&lt;scheme&gt;://&lt;host&gt;/console/invite/#&lt;token&gt;</c>. <see langword="null"/> in a dry run.</param>
/// <param name="Replaced">Whether it replaced an earlier invitation for this email, whose link no longer works.</param>
internal sealed record InvitationCreatedBody(InvitationId Id, string Email, string Role, InvitationInviter? InvitedBy, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset ExpiresAt, bool Expired,
    string? Token, string? AcceptUrl, bool Replaced);

/// <summary>
/// The admin invitation endpoints (spec 0011, "Invite", "Read one invitation", "List invitations", "Revoke"):
/// <c>POST</c>, <c>GET</c> and <c>DELETE /v1/invitations</c>. Every one needs an admin.
/// </summary>
internal static partial class InvitationEndpoints
{
    public const string ConsoleInvitePath = "/console/invite/#";

    private const string Select = """
        SELECT i.id, i.email, i.role, i.invited_by, a.name, i.created_at, i.updated_at, i.expires_at
        FROM auth.invitations i LEFT JOIN auth.accounts a ON a.id = i.invited_by
        """;

    public static void Map(RouteGroupBuilder invitations)
    {
        invitations.MapPost("", CreateAsync)
            .RequiresRole(ApiRole.Admin)
            .WithSecretResponse()
            .WithName("invitation.create")
            .WithSummary("Invite an email with a role, and get the one time link to share. Inviting the same email again replaces its link.")
            .WithErrors(AuthErrors.InvitationEmailTaken, AuthErrors.CsrfFailed);

        invitations.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Admin)
            .WithName("invitation.list")
            .WithSummary("List every invitation, oldest first, pending and expired.");

        invitations.MapGet("/{invitation_id}", GetAsync)
            .RequiresRole(ApiRole.Admin)
            .WithName("invitation.get")
            .WithSummary("Get one invitation.")
            .WithErrors(AuthErrors.InvitationNotFound);

        invitations.MapDelete("/{invitation_id}", RevokeAsync)
            .RequiresRole(ApiRole.Admin)
            .WithName("invitation.revoke")
            .WithSummary("Revoke an invitation: its link stops working at once.")
            .WithErrors(AuthErrors.InvitationNotFound, AuthErrors.CsrfFailed);
    }

    private static async Task<Results<Created<InvitationCreatedBody>, ProblemResult>> CreateAsync(
        CreateInvitationRequest request,
        HttpContext http,
        AuthDbContext db,
        SessionIssuer sessions,
        IMembershipDirectory members,
        IAuditWriter audit,
        ITenantContext tenant,
        IDryRunContext dryRun,
        AuthMetrics metrics,
        TimeProvider time,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var errors = new List<FieldError>();
        if (!AccountEmail.TryCreate(request.Email, out var email, out var emailReason))
        {
            errors.Add(new FieldError("body", "email", "invalid_format", emailReason));
        }

        if (!ApiRoles.TryParse(request.Role, out var role))
        {
            errors.Add(new FieldError("body", "role", "invalid", "A role is admin, developer or viewer."));
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        var token = InvitationTokens.Create();
        var now = time.GetUtcNow();
        var inviter = http.Features.Get<SessionCaller>()?.Session;
        var invitedBy = inviter?.AccountId;
        var lifetime = sessions.Settings.Invitations.Lifetime;
        Invitation invitation;
        bool replaced;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            // The role was read at the start of the request. Under the inviter lock, read it again: a demotion or removal
            // that lands meanwhile either revokes this invitation after it commits, or is seen here (spec 0011).
            if (inviter is not null)
            {
                await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"orvano.inviter:" + inviter.AccountId.Value}, 0))", cancellationToken).ConfigureAwait(false);
                var membership = await members.FindByAccountAsync(inviter.AccountId, cancellationToken).ConfigureAwait(false);
                if (membership is null)
                {
                    return PlatformErrors.AuthForbidden.Problem("This call needs a member of the organization.");
                }

                if (!ApiRoles.TryParse(membership.Role, out var held) || held < ApiRole.Admin)
                {
                    return AccessErrors.RoleRequired.Problem($"This call needs the admin role or higher, and you are a {membership.Role}.");
                }
            }

            await LockEmailAsync(db, email!.Normalized, cancellationToken).ConfigureAwait(false);
            if (await db.Accounts.AnyAsync(a => a.EmailNormalized == email.Normalized, cancellationToken).ConfigureAwait(false))
            {
                return AuthErrors.InvitationEmailTaken.Problem("An account with this email exists already.");
            }

            var existing = await db.Invitations.SingleOrDefaultAsync(i => i.EmailNormalized == email.Normalized, cancellationToken).ConfigureAwait(false);
            replaced = existing is not null;
            if (existing is not null)
            {
                existing.Renew(email, role, token.Hash, invitedBy, now, lifetime);
                invitation = existing;
            }
            else
            {
                invitation = Invitation.Create(email, role, token.Hash, invitedBy, now, lifetime);
                db.Invitations.Add(invitation);
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await sessions.WriteEventAsync(transaction, InvitationCreated.Definition, new InvitationCreated(invitation.Id, role.ToName(), replaced), now, cancellationToken).ConfigureAwait(false);
            await WriteAuditAsync(db, audit, tenant, transaction, InvitationCreated.Type, invitation, "after", now, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        var shown = dryRun.Active ? null : token.Text;
        if (!dryRun.Active)
        {
            metrics.Invitation(replaced ? "replaced" : "created");
            var logger = loggers.CreateLogger(typeof(InvitationEndpoints));
            var roleName = role.ToName();
            LogCreated(logger, invitation.Id, roleName, replaced);
        }

        var body = BodyOf(invitation, inviter is null ? null : new InvitationInviter(inviter.AccountId, inviter.Name), now);
        return ApiResults.Created($"/v1/invitations/{invitation.Id}", new InvitationCreatedBody(
            body.Id, body.Email, body.Role, body.InvitedBy, body.CreatedAt, body.UpdatedAt, body.ExpiresAt, body.Expired,
            shown, shown is null ? null : AcceptUrl(http.Request, shown), replaced));
    }

    private static async Task<Ok<Page<InvitationBody>>> ListAsync(PageRequest page, NpgsqlDataSource database, TimeProvider time, CancellationToken cancellationToken)
    {
        DateTimeOffset? afterTime = null;
        var afterId = Guid.Empty;
        if (page.AfterKeys(2) is { } keys)
        {
            if (keys[0].ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(keys[0].GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                || keys[1].ValueKind != JsonValueKind.String
                || !InvitationId.TryParse(keys[1].GetString(), null, out var id))
            {
                throw PageRequest.InvalidCursor();
            }

            afterTime = at;
            afterId = id.Value;
        }

        var now = time.GetUtcNow();
        await using var command = database.CreateCommand(Select + """
             WHERE ($1::timestamptz IS NULL OR (i.created_at, i.id) > ($1, $2))
            ORDER BY i.created_at, i.id
            LIMIT $3
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)afterTime ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        command.Parameters.Add(new NpgsqlParameter { Value = afterId, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = page.Limit + 1, NpgsqlDbType = NpgsqlDbType.Integer });
        var rows = new List<InvitationBody>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(Read(reader, now));
            }
        }

        return TypedResults.Ok(page.ToPage(rows, i => [i.CreatedAt, i.Id.ToString()]));
    }

    private static async Task<Results<Ok<InvitationBody>, ProblemResult>> GetAsync(
        [FromRoute(Name = "invitation_id")] InvitationId invitationId, NpgsqlDataSource database, TimeProvider time, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(Select + " WHERE i.id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = invitationId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? TypedResults.Ok(Read(reader, time.GetUtcNow()))
            : AuthErrors.InvitationNotFound.Problem($"No invitation has the ID {invitationId}.");
    }

    private static async Task<Results<NoContent, ProblemResult>> RevokeAsync(
        [FromRoute(Name = "invitation_id")] InvitationId invitationId,
        AuthDbContext db,
        SessionIssuer sessions,
        IAuditWriter audit,
        ITenantContext tenant,
        IDryRunContext dryRun,
        AuthMetrics metrics,
        TimeProvider time,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var invitation = await db.Invitations.FromSql($"SELECT * FROM auth.invitations WHERE id = {invitationId.Value} FOR UPDATE")
                .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (invitation is null)
            {
                return AuthErrors.InvitationNotFound.Problem($"No invitation has the ID {invitationId}.");
            }

            db.Invitations.Remove(invitation);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await sessions.WriteEventAsync(transaction, InvitationRevoked.Definition, new InvitationRevoked(invitation.Id, RevokeReasons.Admin), now, cancellationToken).ConfigureAwait(false);
            await WriteAuditAsync(db, audit, tenant, transaction, InvitationRevoked.Type, invitation, "before", now, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!dryRun.Active)
        {
            metrics.Invitation("revoked");
            var logger = loggers.CreateLogger(typeof(InvitationEndpoints));
            LogRevoked(logger, invitationId, RevokeReasons.Admin);
        }

        return ApiResults.NoContent();
    }

    /// <summary>
    /// The email lock of spec 0011: invite and accept for one email queue on it, so no invitation ever exists for an
    /// email that has an account, even when an invite and an accept race.
    /// </summary>
    public static Task LockEmailAsync(AuthDbContext db, string emailNormalized, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"orvano.invite:" + emailNormalized}, 0))", cancellationToken);

    /// <summary><c>&lt;scheme&gt;://&lt;host&gt;/console/invite/#&lt;token&gt;</c>, from the request after the forwarded headers stage.</summary>
    public static string AcceptUrl(HttpRequest request, string token)
    {
        ArgumentNullException.ThrowIfNull(request);
        return OriginRules.Of(request.Scheme, request.Host.Value ?? "") + ConsoleInvitePath + token;
    }

    /// <summary>The audit row of an invitation change; its diff holds the email and role under <paramref name="side"/>.</summary>
    public static Task WriteAuditAsync(AuthDbContext db, IAuditWriter audit, ITenantContext tenant, IDbContextTransaction transaction, string action, Invitation invitation, string side, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invitation);
        return audit.WriteAsync((NpgsqlConnection)db.Database.GetDbConnection(), SessionIssuer.Raw(transaction),
            new AuditEntry(action, "invitation", invitation.Id.ToString(), Diff(invitation, side), tenant.OrganizationId, null, now), cancellationToken);
    }

    /// <summary><c>{"&lt;side&gt;": {"email": ..., "role": ...}}</c>.</summary>
    public static JsonElement Diff(Invitation invitation, string side)
    {
        ArgumentNullException.ThrowIfNull(invitation);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartObject(side);
            writer.WriteString("email", invitation.Email);
            writer.WriteString("role", invitation.Role.ToName());
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    private static InvitationBody BodyOf(Invitation invitation, InvitationInviter? inviter, DateTimeOffset now) =>
        new(invitation.Id, invitation.Email, invitation.Role.ToName(), inviter, invitation.CreatedAt, invitation.UpdatedAt, invitation.ExpiresAt, invitation.IsExpired(now));

    private static InvitationBody Read(NpgsqlDataReader reader, DateTimeOffset now)
    {
        var expiresAt = reader.GetFieldValue<DateTimeOffset>(7);
        return new InvitationBody(
            InvitationId.From(reader.GetGuid(0)),
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) || reader.IsDBNull(4) ? null : new InvitationInviter(AccountId.From(reader.GetGuid(3)), reader.GetString(4)),
            reader.GetFieldValue<DateTimeOffset>(5),
            reader.GetFieldValue<DateTimeOffset>(6),
            expiresAt,
            expiresAt <= now);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Invitation {InvitationId} created with the role {Role} (replaced: {Replaced})")]
    private static partial void LogCreated(ILogger logger, InvitationId invitationId, string role, bool replaced);

    [LoggerMessage(Level = LogLevel.Information, Message = "Invitation {InvitationId} revoked ({Reason})")]
    internal static partial void LogRevoked(ILogger logger, InvitationId invitationId, string reason);
}

/// <summary>The <c>reason</c> of <c>invitation.revoked</c>.</summary>
internal static class RevokeReasons
{
    public const string Admin = "admin";
    public const string InviterRemoved = "inviter_removed";
    public const string InviterDemoted = "inviter_demoted";
}
