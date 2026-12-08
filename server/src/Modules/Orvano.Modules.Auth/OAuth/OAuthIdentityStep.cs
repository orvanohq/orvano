using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Core;
using Orvano.Modules.Auth.PasswordSignIn;
using Orvano.Modules.Auth.Persistence;
using Orvano.Modules.Auth.Users;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.OAuth;

/// <summary>What <see cref="OAuthIdentityStep.RunAsync"/> answers.</summary>
internal abstract record IdentityStepResult
{
    private IdentityStepResult()
    {
    }

    /// <summary>The user to start a session for, and what the step changed on the way.</summary>
    public sealed record SignedIn(User User, bool Created, bool Linked, bool Cleared, IReadOnlyList<UserSessionId> Ended) : IdentityStepResult;

    /// <summary>A refusal of spec 0022 (disabled, email unverified, conflict, no account): the metric result and the answer.</summary>
    public sealed record Refused(string Result, ProblemResult Problem) : IdentityStepResult;

    /// <summary>Another change to the user finished first: the caller answers <c>503</c> <c>auth.busy</c> and rolls back.</summary>
    public sealed record Raced : IdentityStepResult;
}

/// <summary>
/// The find, join or create step of a Google or Apple sign in (spec 0022, AC-7 to AC-10), shared by the web flow's
/// sign in (<see cref="OAuthSignIn"/>) and the native ID token sign in (<see cref="IdTokenSignIn"/>, spec 0025): with
/// verified claims it finds the user by the identity, else by a verified email, else creates one, links the identity,
/// and leaves the transaction open for the caller to start the session. Both callers choose the actor with
/// <see cref="FindActorAsync"/> before their transaction, since the actor is set once per request.
/// </summary>
internal sealed partial class OAuthIdentityStep(
    SessionStarter starter,
    SignInMethods.SignInGate methods,
    IOutboxWriter outbox,
    IAuditWriter audit,
    ChangeCommitter committer,
    IDryRunContext dryRun,
    AuthMetrics metrics,
    ILogger<OAuthIdentityStep> logger)
{
    /// <summary>
    /// The unlocked read that picks the actor: the user of the identity, else the user with the verified email, else
    /// <see langword="null"/> (a new user would be created).
    /// </summary>
    public static async Task<UserId?> FindActorAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string provider, ProviderClaims claims,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claims);
        var identity = await UserIdentityStore.FindBySubjectAsync(connection, transaction, provider, claims.Subject, forUpdate: false, cancellationToken)
            .ConfigureAwait(false);
        if (identity is not null)
        {
            return identity.UserId;
        }

        if (claims.EmailVerified && UserEmail.TryCreate(claims.Email, out var email, out _))
        {
            var user = await UserSessionRows.ReadUserByEmailAsync(connection, transaction, email.Normalized, forUpdate: false, cancellationToken).ConfigureAwait(false);
            return user?.Id;
        }

        return null;
    }

    /// <summary>
    /// Runs the step under locks (the identity, then the user) in the caller's transaction. <paramref name="actorExists"/>
    /// says whether <paramref name="actorId"/> came from <see cref="FindActorAsync"/> (an existing user) or is new.
    /// </summary>
    public async Task<IdentityStepResult> RunAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AnonymousProject project, string provider,
        ProviderClaims claims, bool createUser, UserId actorId, bool actorExists, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(claims);
        var identity = await UserIdentityStore.FindBySubjectAsync(connection, transaction, provider, claims.Subject, forUpdate: true, cancellationToken).ConfigureAwait(false);
        UserEmail? claimedEmail = null;
        if (claims.Email is not null && UserEmail.TryCreate(claims.Email, out var parsed, out _))
        {
            claimedEmail = parsed;
        }

        User? user;
        if (identity is not null)
        {
            user = await UserSessionRows.ReadUserAsync(connection, transaction, identity.UserId, forUpdate: true, cancellationToken).ConfigureAwait(false);
        }
        else if (claims.EmailVerified && claimedEmail is not null)
        {
            user = await UserSessionRows.ReadUserByEmailAsync(connection, transaction, claimedEmail.Normalized, forUpdate: true, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            user = null;
        }

        // 0. The provider must still be on.
        var settings = await OAuthProviderStore.ReadAsync(connection, transaction, project.ProjectId, provider, forUpdate: false, cancellationToken).ConfigureAwait(false);
        if (settings is not { Enabled: true })
        {
            return new IdentityStepResult.Refused("disabled", OAuthFlowAnswers.Disabled(provider));
        }

        var ended = new List<UserSessionId>();
        if (identity is not null)
        {
            // 1. A known identity signs in its own user.
            if (user is null || user.Id != actorId)
            {
                return new IdentityStepResult.Raced();
            }

            await UserIdentityStore.RefreshAsync(connection, transaction, identity.Id, claims.Email, claims.EmailVerified, claims.Name, now, cancellationToken)
                .ConfigureAwait(false);
            return new IdentityStepResult.SignedIn(user, false, false, false, ended);
        }

        if (!claims.EmailVerified || claimedEmail is null)
        {
            // 2. Without a verified email the identity can neither join a user nor start one.
            return new IdentityStepResult.Refused("email_unverified",
                AuthErrors.OAuthEmailUnverified.Problem($"{Title(provider)} has not verified this account's email."));
        }

        if (user is not null)
        {
            // 3. A user has the email: link this identity to it.
            if (user.Id != actorId)
            {
                return new IdentityStepResult.Raced();
            }

            if (await UserIdentityStore.FindByUserAsync(connection, transaction, user.Id, provider, cancellationToken).ConfigureAwait(false) is not null)
            {
                return new IdentityStepResult.Refused("conflict",
                    AuthErrors.IdentityConflict.Problem($"This user already signs in with another {Title(provider)} account."));
            }

            var cleared = false;
            if (user.EmailVerifiedAt is null)
            {
                cleared = await EmailProof.ProveAsync(outbox, audit, connection, transaction, project.OrganizationId, user, provider, ended, now, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (!await LinkAsync(connection, transaction, project, user, provider, claims, newUser: false, now, cancellationToken).ConfigureAwait(false))
            {
                return new IdentityStepResult.Raced();
            }

            return new IdentityStepResult.SignedIn(user, false, true, cleared, ended);
        }

        // 4. Nobody has the account or the email.
        if (!createUser)
        {
            return new IdentityStepResult.Refused("no_account",
                AuthErrors.OAuthNoAccount.Problem($"No user has this {Title(provider)} account or its email, and this sign in does not create one."));
        }

        // Spec 0027, AC-14: closed sign ups refuse a new user; the code sign in deletes its flow, as for no_account.
        if (!await methods.AllowsSignUpAsync(project.ProjectId, cancellationToken).ConfigureAwait(false))
        {
            methods.Refused(SignInRefusals.SignUpDisabled, provider, project.ProjectId);
            return new IdentityStepResult.Refused("sign_up_disabled", SignInMethods.SignInGate.SignUpClosed());
        }

        if (actorExists)
        {
            return new IdentityStepResult.Raced();
        }

        user = User.Create(project.ProjectId, claimedEmail, now, actorId);
        user.MarkEmailVerified(now);
        try
        {
            await UserSessionRows.InsertUserAsync(connection, transaction, user, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation
            && exception.ConstraintName == AuthDbContext.UserEmailIndex)
        {
            return new IdentityStepResult.Raced();
        }

        await UserEndpoints.WriteCreatedAsync(outbox, audit, connection, transaction, project.OrganizationId, user, cancellationToken).ConfigureAwait(false);
        await UserChanges.EmailVerifiedAsync(outbox, audit, connection, transaction, project.OrganizationId, user, provider, now, cancellationToken).ConfigureAwait(false);
        if (!await LinkAsync(connection, transaction, project, user, provider, claims, newUser: true, now, cancellationToken).ConfigureAwait(false))
        {
            return new IdentityStepResult.Raced();
        }

        return new IdentityStepResult.SignedIn(user, true, false, false, ended);
    }

    /// <summary>
    /// Starts the session for a <see cref="IdentityStepResult.SignedIn"/>, commits, and records the metrics and logs of
    /// spec 0022 AC-12. Answers spec 0016's <c>201</c>.
    /// </summary>
    public async Task<Created<UserTokensBody>> FinishAsync(HttpContext context, NpgsqlConnection connection, NpgsqlTransaction transaction,
        AnonymousProject project, string provider, IdentityStepResult.SignedIn signedIn, IPAddress? ip, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(signedIn);
        var user = signedIn.User;
        var started = await starter.StartInAsync(connection, transaction, project.OrganizationId, user, provider, ip, PasswordFlow.UserAgent(context), now, cancellationToken)
            .ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);

        if (!dryRun.Active)
        {
            metrics.OAuthSignIn(provider, signedIn.Created ? "created" : signedIn.Linked ? "linked" : "signed_in");
            if (signedIn.Created)
            {
                LogUserCreated(logger, user.Id, provider, project.ProjectId);
            }

            if (signedIn.Cleared)
            {
                metrics.UnprovenPasswordCleared();
                metrics.UserPasswordChanged(UserChanges.ReasonCleared);
                metrics.UserSessionsEnded(EndReasons.PasswordCleared, signedIn.Ended.Count);
                foreach (var sessionId in signedIn.Ended)
                {
                    SessionStarter.LogEnded(logger, sessionId, user.Id, EndReasons.PasswordCleared);
                }
            }
        }

        starter.Completed(started);
        return ApiResults.Created("/v1/auth/session", starter.Body(started, user));
    }

    /// <summary>The <c>503</c> for a sign in that lost a race with a change to its user; the same request again works.</summary>
    public ProblemResult Raced(string provider)
    {
        Count(provider, "busy");
        return AuthErrors.Busy.Problem("Another change to this user finished first. Send the same request again.").WithHeader("Retry-After", "1");
    }

    /// <summary>Counts a sign in outcome in <c>orvano.auth.oauth_sign_ins</c>, except during a dry run.</summary>
    public void Count(string provider, string result)
    {
        if (!dryRun.Active)
        {
            metrics.OAuthSignIn(provider, result);
        }
    }

    // Inserts the identity for the user and writes user.identity_linked. False when another sign in linked it first: the
    // caller answers 503, and the whole transaction rolls back.
    private async Task<bool> LinkAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AnonymousProject project, User user, string provider,
        ProviderClaims claims, bool newUser, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var identity = new UserIdentity(UserIdentityId.New(), project.ProjectId, user.Id, provider, claims.Subject, claims.Email, claims.EmailVerified,
            claims.Name, now, now);
        try
        {
            await UserIdentityStore.InsertAsync(connection, transaction, identity, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation
            && exception.ConstraintName is AuthDbContext.IdentitySubjectIndex or AuthDbContext.IdentityUserProviderIndex)
        {
            return false;
        }

        await UserChanges.IdentityLinkedAsync(outbox, audit, connection, transaction, project.OrganizationId, identity, newUser, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static string Title(string provider) => provider == OAuthProviderNames.Apple ? "Apple" : "Google";

    [LoggerMessage(Level = LogLevel.Information, Message = "Created the user {UserId} at their first {Provider} sign in in the project {ProjectId}")]
    private static partial void LogUserCreated(ILogger logger, UserId userId, string provider, ProjectId projectId);
}
