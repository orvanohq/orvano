using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Auth.EmailLinks;
using Orvano.Modules.Auth.PasswordSignIn;
using Orvano.Modules.Auth.SigningKeys;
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
/// one time code and PKCE verifier for a session. The find, join or create step is <see cref="OAuthIdentityStep"/>,
/// shared with the native ID token sign in (spec 0025), and it ends in <see cref="SessionStarter"/>.
/// </summary>
internal sealed class OAuthSignIn(
    TenantContextHolder tenant,
    NpgsqlDataSource database,
    IProjectDirectory projects,
    SessionStarter starter,
    OAuthIdentityStep step,
    Security.AuthLimiter authLimits,
    IdempotencyClaim idempotency,
    ChangeCommitter committer,
    IDryRunContext dryRun,
    TimeProvider time)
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
        if (await authLimits.CheckAsync(project.ProjectId, Security.AuthLimitNames.SignInPerIp, null, ip, null, cancellationToken).ConfigureAwait(false) is { } limited)
        {
            return limited;
        }

        if (!limiter.Allows(ip, code.Hash))
        {
            return EmailLinkFlow.Limited(limiter);
        }

        // The first read, with no lock: the flow, and from its claims the user this sign in acts as.
        var now = time.GetUtcNow();
        OAuthFlow? flow;
        UserId? existing = null;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await SigningKeyJobs.UseProjectAsync(connection, transaction, project.ProjectId, cancellationToken).ConfigureAwait(false);
            flow = await OAuthFlowStore.FindByCodeAsync(connection, transaction, code.Hash, forUpdate: false, cancellationToken).ConfigureAwait(false);
            if (flow is { IsAuthorized: true, Subject: not null })
            {
                existing = await OAuthIdentityStep.FindActorAsync(connection, transaction, flow.Provider, ClaimsOf(flow), cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (flow is not { IsAuthorized: true, Subject: not null } || flow.ExpiresAt <= now)
        {
            return Refuse(limiter, code.Hash, flow?.Provider);
        }

        var provider = flow.Provider;
        if (!PkceChallenge.Matches(flow.CodeChallenge, request.CodeVerifier))
        {
            // A wrong verifier burns the code: whoever holds it without the verifier never gets a second try.
            if (!dryRun.Active)
            {
                await DeleteFlowAsync(project.ProjectId, code.Hash, cancellationToken).ConfigureAwait(false);
            }

            return Refuse(limiter, code.Hash, provider);
        }

        // The actor is set once per request, so it is chosen first; then the signing key in a transaction of its own.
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

        // Lock order: the flow, then the identity and the user in the step; EmailProof and the start lock the user's
        // tokens and sessions after.
        var locked = await OAuthFlowStore.FindByCodeAsync(main, tx, code.Hash, forUpdate: true, cancellationToken).ConfigureAwait(false);
        if (locked is not { IsAuthorized: true, Subject: not null } || locked.ExpiresAt <= now || locked.Subject != flow.Subject)
        {
            return Refuse(limiter, code.Hash, provider);
        }

        var result = await step.RunAsync(main, tx, project, provider, ClaimsOf(locked), locked.CreateUser, actorId, existing is not null, now, cancellationToken)
            .ConfigureAwait(false);
        switch (result)
        {
            case IdentityStepResult.Refused refused:
                return await RefuseInAsync(main, tx, code.Hash, provider, refused, cancellationToken).ConfigureAwait(false);
            case IdentityStepResult.SignedIn signedIn:
                // The code is spent; the session starts.
                await OAuthFlowStore.DeleteByCodeAsync(main, tx, code.Hash, cancellationToken).ConfigureAwait(false);
                try
                {
                    return await step.FinishAsync(context, main, tx, project, provider, signedIn, ip, now, cancellationToken).ConfigureAwait(false);
                }
                catch (ApiException exception) when (SessionStarter.IsBlocked(exception))
                {
                    // Spec 0027 AC-7: a blocked user gets nothing from this flow; the link and proof roll back, the
                    // code is spent in its own statement so it cannot be replayed. A dry run keeps it.
                    await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    if (!dryRun.Active)
                    {
                        await DeleteFlowAsync(project.ProjectId, code.Hash, cancellationToken).ConfigureAwait(false);
                    }

                    throw;
                }
            default:
                return step.Raced(provider);
        }
    }

    private static ProviderClaims ClaimsOf(OAuthFlow flow) => new(flow.Subject!, flow.Email, flow.EmailVerified ?? false, flow.Name);

    // A refusal under the locks: the flow is spent, the request is final (its key marked committed), nothing else changes.
    private async Task<Results<Created<UserTokensBody>, ProblemResult>> RefuseInAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, byte[] codeHash,
        string provider, IdentityStepResult.Refused refused, CancellationToken cancellationToken)
    {
        await OAuthFlowStore.DeleteByCodeAsync(connection, transaction, codeHash, cancellationToken).ConfigureAwait(false);
        await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        step.Count(provider, refused.Result);
        return refused.Problem;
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
    private ProblemResult Refuse(RejectionLimiter limiter, byte[] codeHash, string? provider)
    {
        limiter.Rejected(tenant.ClientIp, codeHash);
        step.Count(provider ?? "unknown", "code_invalid");
        return OAuthFlowAnswers.CodeInvalid();
    }
}
