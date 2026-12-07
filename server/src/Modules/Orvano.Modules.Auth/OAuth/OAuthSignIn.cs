using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Auth.EmailLinks;
using Orvano.Modules.Auth.PasswordSignIn;
using Orvano.Modules.Auth.Persistence;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Modules.Auth.Users;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.OAuth;

/// <summary>Someone swapping the one time code from a Google or Apple sign in for a session.</summary>
internal sealed class OAuthSignInRequest
{
    /// <summary>The <c>orvano_token</c> Orvano added to your page's address after the provider sent the person back.</summary>
    [Required]
    public required string Code { get; init; }

    /// <summary>The PKCE verifier whose challenge your page sent to <c>auth.start_oauth</c>: 43 to 128 characters.</summary>
    [Required]
    public required string CodeVerifier { get; init; }
}

/// <summary>
/// The sign in step of a Google or Apple sign in (spec 0022, "Sign in", AC-7 to AC-11): swaps an authorized flow's
/// one time code and PKCE verifier for a session. It finds the user by the identity, else by a verified email, else
/// creates one, links the identity, and ends in <see cref="SessionStarter"/>.
/// </summary>
internal sealed partial class OAuthSignIn(
    TenantContextHolder tenant,
    NpgsqlDataSource database,
    IProjectDirectory projects,
    SessionStarter starter,
    IOutboxWriter outbox,
    IAuditWriter audit,
    IdempotencyClaim idempotency,
    ChangeCommitter committer,
    IDryRunContext dryRun,
    AuthMetrics metrics,
    TimeProvider time,
    ILogger<OAuthSignIn> logger)
{
    /// <summary>Signs in with <paramref name="request"/>. A refused code counts in <paramref name="limiter"/>.</summary>
    public async Task<Results<Created<UserTokensBody>, ProblemResult>> SignInAsync(HttpContext context, AnonymousProject project, OAuthSignInRequest request,
        RejectionLimiter limiter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(limiter);

        // Format checks read nothing and count nothing.
        if (!EmailToken.TryParse(request.Code, out var code) || !PkceChallenge.IsVerifier(request.CodeVerifier))
        {
            return OAuthFlowAnswers.CodeInvalid();
        }

        var ip = tenant.ClientIp;
        if (!limiter.Allows(ip))
        {
            return EmailLinkFlow.Limited(limiter);
        }

        // The first read, with no lock: the flow, and from its claims the user this sign in acts as.
        var now = time.GetUtcNow();
        OAuthFlow? flow;
        UserIdentity? knownIdentity = null;
        User? knownUser = null;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await SigningKeyJobs.UseProjectAsync(connection, transaction, project.ProjectId, cancellationToken).ConfigureAwait(false);
            flow = await OAuthFlowStore.FindByCodeAsync(connection, transaction, code.Hash, forUpdate: false, cancellationToken).ConfigureAwait(false);
            if (flow is { IsAuthorized: true, Subject: not null })
            {
                knownIdentity = await UserIdentityStore.FindBySubjectAsync(connection, transaction, flow.Provider, flow.Subject, forUpdate: false, cancellationToken)
                    .ConfigureAwait(false);
                if (knownIdentity is null && flow.EmailVerified == true && UserEmail.TryCreate(flow.Email, out var email, out _))
                {
                    knownUser = await UserSessionRows.ReadUserByEmailAsync(connection, transaction, email.Normalized, forUpdate: false, cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (flow is not { IsAuthorized: true, Subject: not null } || flow.ExpiresAt <= now)
        {
            return Refuse(limiter, flow?.Provider, "code_invalid");
        }

        var provider = flow.Provider;
        if (!PkceChallenge.Matches(flow.CodeChallenge, request.CodeVerifier))
        {
            // A wrong verifier burns the code: whoever holds it without the verifier never gets a second try.
            if (!dryRun.Active)
            {
                await DeleteFlowAsync(project.ProjectId, code.Hash, cancellationToken).ConfigureAwait(false);
            }

            return Refuse(limiter, provider, "code_invalid");
        }

        // The actor is set once per request, so it is chosen first; then the signing key in a transaction of its own.
        var existing = knownIdentity?.UserId ?? knownUser?.Id;
        var actorId = existing ?? UserId.New();
        PasswordFlow.ActAs(tenant, project, actorId);
        if (!await starter.EnsureSigningKeyAsync(project.ProjectId, project.OrganizationId, cancellationToken).ConfigureAwait(false))
        {
            return SessionStarter.ProjectGone(project.ProjectId);
        }

        now = time.GetUtcNow();
        await using var main = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await main.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(main, tx, project.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(main, tx, project.ProjectId, cancellationToken).ConfigureAwait(false))
        {
            return SessionStarter.ProjectGone(project.ProjectId);
        }

        // Lock order: the identity, the user, the flow; EmailProof and the start lock the user's tokens and sessions after.
        var identity = await UserIdentityStore.FindBySubjectAsync(main, tx, provider, flow.Subject, forUpdate: true, cancellationToken).ConfigureAwait(false);
        UserEmail? claimedEmail = null;
        if (flow.Email is not null && UserEmail.TryCreate(flow.Email, out var parsed, out _))
        {
            claimedEmail = parsed;
        }

        User? user;
        if (identity is not null)
        {
            user = await UserSessionRows.ReadUserAsync(main, tx, identity.UserId, forUpdate: true, cancellationToken).ConfigureAwait(false);
        }
        else if (flow.EmailVerified == true && claimedEmail is not null)
        {
            user = await UserSessionRows.ReadUserByEmailAsync(main, tx, claimedEmail.Normalized, forUpdate: true, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            user = null;
        }

        var locked = await OAuthFlowStore.FindByCodeAsync(main, tx, code.Hash, forUpdate: true, cancellationToken).ConfigureAwait(false);
        if (locked is not { IsAuthorized: true } || locked.ExpiresAt <= now || locked.Subject != flow.Subject)
        {
            return Refuse(limiter, provider, "code_invalid");
        }

        // 0. The provider must still be on.
        var settings = await OAuthProviderStore.ReadAsync(main, tx, project.ProjectId, provider, forUpdate: false, cancellationToken).ConfigureAwait(false);
        if (settings is not { Enabled: true })
        {
            return await RefuseInAsync(main, tx, code.Hash, provider, "disabled", OAuthFlowAnswers.Disabled(provider), cancellationToken).ConfigureAwait(false);
        }

        var created = false;
        var linked = false;
        var cleared = false;
        var ended = new List<UserSessionId>();
        if (identity is not null)
        {
            // 1. A known identity signs in its own user.
            if (user is null || user.Id != actorId)
            {
                return Raced(provider);
            }

            await UserIdentityStore.RefreshAsync(main, tx, identity.Id, locked.Email, locked.EmailVerified ?? false, locked.Name, now, cancellationToken).ConfigureAwait(false);
        }
        else if (locked.EmailVerified != true || claimedEmail is null)
        {
            // 2. Without a verified email the identity can neither join a user nor start one.
            return await RefuseInAsync(main, tx, code.Hash, provider, "email_unverified",
                AuthErrors.OAuthEmailUnverified.Problem($"{Title(provider)} has not verified this account's email."), cancellationToken).ConfigureAwait(false);
        }
        else if (user is not null)
        {
            // 3. A user has the email: link this identity to it.
            if (user.Id != actorId)
            {
                return Raced(provider);
            }

            if (await UserIdentityStore.FindByUserAsync(main, tx, user.Id, provider, cancellationToken).ConfigureAwait(false) is not null)
            {
                return await RefuseInAsync(main, tx, code.Hash, provider, "conflict",
                    AuthErrors.IdentityConflict.Problem($"This user already signs in with another {Title(provider)} account."), cancellationToken).ConfigureAwait(false);
            }

            if (user.EmailVerifiedAt is null)
            {
                cleared = await EmailProof.ProveAsync(outbox, audit, main, tx, project.OrganizationId, user, provider, ended, now, cancellationToken).ConfigureAwait(false);
            }

            if (await LinkAsync(main, tx, project, user, locked, newUser: false, now, cancellationToken).ConfigureAwait(false) is null)
            {
                return Raced(provider);
            }

            linked = true;
        }
        else
        {
            // 4. Nobody has the account or the email.
            if (!locked.CreateUser)
            {
                return await RefuseInAsync(main, tx, code.Hash, provider, "no_account",
                    AuthErrors.OAuthNoAccount.Problem($"No user has this {Title(provider)} account or its email, and this sign in does not create one."), cancellationToken)
                    .ConfigureAwait(false);
            }

            if (existing is not null)
            {
                return Raced(provider);
            }

            user = User.Create(project.ProjectId, claimedEmail, now, actorId);
            user.MarkEmailVerified(now);
            try
            {
                await UserSessionRows.InsertUserAsync(main, tx, user, cancellationToken).ConfigureAwait(false);
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation
                && exception.ConstraintName == AuthDbContext.UserEmailIndex)
            {
                return Raced(provider);
            }

            await UserEndpoints.WriteCreatedAsync(outbox, audit, main, tx, project.OrganizationId, user, cancellationToken).ConfigureAwait(false);
            await UserChanges.EmailVerifiedAsync(outbox, audit, main, tx, project.OrganizationId, user, provider, now, cancellationToken).ConfigureAwait(false);
            if (await LinkAsync(main, tx, project, user, locked, newUser: true, now, cancellationToken).ConfigureAwait(false) is null)
            {
                return Raced(provider);
            }

            created = true;
        }

        // 5. The code is spent; the session starts.
        await OAuthFlowStore.DeleteByCodeAsync(main, tx, code.Hash, cancellationToken).ConfigureAwait(false);
        var started = await starter.StartInAsync(main, tx, project.OrganizationId, user, provider, ip, PasswordFlow.UserAgent(context), now, cancellationToken)
            .ConfigureAwait(false);
        await committer.CommitAsync(tx, cancellationToken).ConfigureAwait(false);

        if (!dryRun.Active)
        {
            metrics.OAuthSignIn(provider, created ? "created" : linked ? "linked" : "signed_in");
            if (created)
            {
                LogUserCreated(logger, user.Id, provider, project.ProjectId);
            }

            if (cleared)
            {
                metrics.UnprovenPasswordCleared();
                metrics.UserPasswordChanged(UserChanges.ReasonCleared);
                metrics.UserSessionsEnded(EndReasons.PasswordCleared, ended.Count);
                foreach (var sessionId in ended)
                {
                    SessionStarter.LogEnded(logger, sessionId, user.Id, EndReasons.PasswordCleared);
                }
            }
        }

        starter.Completed(started);
        return ApiResults.Created("/v1/auth/session", starter.Body(started, user));
    }

    // Inserts the flow's identity for the user and writes user.identity_linked. Null when another sign in linked it first:
    // the caller answers 503, and the whole transaction rolls back.
    private async Task<UserIdentity?> LinkAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AnonymousProject project, User user, OAuthFlow flow,
        bool newUser, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var identity = new UserIdentity(UserIdentityId.New(), project.ProjectId, user.Id, flow.Provider, flow.Subject!, flow.Email, flow.EmailVerified ?? false,
            flow.Name, now, now);
        try
        {
            await UserIdentityStore.InsertAsync(connection, transaction, identity, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation
            && exception.ConstraintName is AuthDbContext.IdentitySubjectIndex or AuthDbContext.IdentityUserProviderIndex)
        {
            return null;
        }

        await UserChanges.IdentityLinkedAsync(outbox, audit, connection, transaction, project.OrganizationId, identity, newUser, cancellationToken).ConfigureAwait(false);
        return identity;
    }

    // A refusal under the locks: the flow is spent, the request is final (its key marked committed), nothing else changes.
    private async Task<Results<Created<UserTokensBody>, ProblemResult>> RefuseInAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, byte[] codeHash,
        string provider, string result, ProblemResult problem, CancellationToken cancellationToken)
    {
        await OAuthFlowStore.DeleteByCodeAsync(connection, transaction, codeHash, cancellationToken).ConfigureAwait(false);
        await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            metrics.OAuthSignIn(provider, result);
        }

        return problem;
    }

    private async Task DeleteFlowAsync(ProjectId projectId, byte[] codeHash, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        await OAuthFlowStore.DeleteByCodeAsync(connection, transaction, codeHash, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    // A code that does not work: one answer whatever the reason, counted in the address limiter. A code that matches no
    // flow has no provider, so its metric says unknown.
    private ProblemResult Refuse(RejectionLimiter limiter, string? provider, string result)
    {
        limiter.Rejected(tenant.ClientIp);
        if (!dryRun.Active)
        {
            metrics.OAuthSignIn(provider ?? "unknown", result);
        }

        return OAuthFlowAnswers.CodeInvalid();
    }

    // The 503 for a sign in that lost a race with a change to its user: the flow is kept, so the same request again works.
    private ProblemResult Raced(string provider)
    {
        if (!dryRun.Active)
        {
            metrics.OAuthSignIn(provider, "busy");
        }

        return AuthErrors.Busy.Problem("Another change to this user finished first. Send the same request again.").WithHeader("Retry-After", "1");
    }

    private static string Title(string provider) => provider == OAuthProviderNames.Apple ? "Apple" : "Google";

    [LoggerMessage(Level = LogLevel.Information, Message = "Created the user {UserId} at their first {Provider} sign in in the project {ProjectId}")]
    private static partial void LogUserCreated(ILogger logger, UserId userId, string provider, ProjectId projectId);
}
