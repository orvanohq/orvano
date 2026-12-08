using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Auth.EmailLinks;
using Orvano.Modules.Auth.PasswordSignIn;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.OAuth;

/// <summary>Someone signing in with the ID token Google's or Apple's sign in sheet gave your app.</summary>
internal sealed class IdTokenSignInRequest
{
    /// <summary>The ID token from the sign in sheet, at most 8,192 characters. It works once.</summary>
    [Required]
    public required string IdToken { get; init; }

    /// <summary>
    /// The raw nonce your app made for this sign in: 32 to 128 characters from <c>A-Z</c>, <c>a-z</c>, <c>0-9</c>,
    /// <c>.</c>, <c>_</c>, <c>~</c> and <c>-</c>. The sheet was given the lowercase hex of its SHA-256.
    /// </summary>
    [Required]
    public required string Nonce { get; init; }

    /// <summary>
    /// Optional: the person's name, 1 to 255 characters, used when the token carries none (Apple gives it to the app
    /// once, outside the token).
    /// </summary>
    public string? Name { get; init; }

    /// <summary>
    /// Optional, <see langword="true"/> when absent. Whether the sign in may create a user when no user has the account
    /// or its email. With <see langword="false"/>, such a sign in answers <c>auth.oauth_no_account</c>.
    /// </summary>
    public bool? CreateUser { get; init; }
}

/// <summary>
/// <c>auth.sign_in_with_id_token</c> (spec 0025, AC-1 to AC-3): swaps the ID token of a native Google or Apple sign in
/// for a session. Tagged <c>client</c>, anonymous, acting in the project in <c>Orvano-Project</c>.
/// </summary>
internal static class IdTokenSignInEndpoint
{
    public static void Map(RouteGroupBuilder auth)
    {
        auth.MapPost("/oauth/{provider}/id_token", SignInAsync)
            .AllowAnonymous()
            .RequiresProject()
            .WithSecretResponse()
            .WithName("auth.sign_in_with_id_token")
            .WithSummary("Sign in with the ID token from Google's or Apple's own sign in sheet in a mobile app, with the raw nonce whose SHA-256 (lowercase hex) the sheet was given. The token must be issued for the provider's client_id or one of its native_client_ids, and it works once; the user is found by the provider account, else by a verified email, else created unless create_user is false.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AuthErrors.IdTokenInvalid, AuthErrors.OAuthProviderDisabled,
                AuthErrors.OAuthProviderUnavailable, AuthErrors.OAuthEmailUnverified, AuthErrors.OAuthNoAccount, AuthErrors.IdentityConflict,
                AuthErrors.RateLimited, CredentialErrors.TokenLookupsLimited, AuthErrors.Busy, AuthErrors.UserBlocked,
                AuthErrors.SignUpDisabled);
    }

    private static async Task<Results<Created<UserTokensBody>, ProblemResult>> SignInAsync(
        [FromRoute(Name = "provider")] string provider,
        IdTokenSignInRequest request,
        HttpContext context,
        TenantContextHolder tenant,
        [FromKeyedServices(RejectionLimiter.UserTokens)] RejectionLimiter limiter,
        IdTokenSignIn signIn,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (PasswordFlow.Anonymous(context, tenant) is not { } project)
        {
            return PasswordFlow.NoCredentials();
        }

        if (!OAuthProviderNames.TryParse(provider, out var name))
        {
            return PlatformErrors.ValidationFailed.Problem(OAuthProviderRules.UnknownProvider(provider));
        }

        if (IdTokenSignIn.Check(request) is { Count: > 0 } errors)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        return await signIn.SignInAsync(context, project, name, request, limiter, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// The native ID token sign in (spec 0025): checks the token against the provider's keys, its saved audiences and the
/// app's nonce (<see cref="ProviderClient.CheckNativeAsync"/>), records it in <c>auth.used_id_tokens</c> so it works
/// once, and ends in <see cref="OAuthIdentityStep"/>, the find, join or create step spec 0022's sign in uses. Like every
/// sign in, it counts against <c>sign_in_per_ip</c> first (spec 0026, AC-4).
/// </summary>
internal sealed partial class IdTokenSignIn(
    TenantContextHolder tenant,
    NpgsqlDataSource database,
    IProjectDirectory projects,
    SessionStarter starter,
    ProviderClient providers,
    Security.AuthLimiter authLimits,
    OAuthIdentityStep step,
    IDryRunContext dryRun,
    AuthMetrics metrics,
    TimeProvider time,
    ILogger<IdTokenSignIn> logger)
{
    private const int MinNonceLength = 32;

    private const int MaxNonceLength = 128;

    private const int MaxNameLength = 255;

    /// <summary>The body checks of AC-2, before any key is read; nothing is counted.</summary>
    public static List<FieldError> Check(IdTokenSignInRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var errors = new List<FieldError>();
        if (request.IdToken is not { Length: > 0 and <= IdTokenCheck.MaxTokenLength })
        {
            errors.Add(new FieldError("body", "id_token", "invalid_format", $"Send the ID token from the sign in sheet: 1 to {IdTokenCheck.MaxTokenLength} characters."));
        }

        if (request.Nonce is not { Length: >= MinNonceLength and <= MaxNonceLength } nonce || !nonce.All(IsNonceCharacter))
        {
            errors.Add(new FieldError("body", "nonce", "invalid_format",
                $"Send the raw nonce: {MinNonceLength} to {MaxNonceLength} characters from A-Z, a-z, 0-9, '.', '_', '~' and '-'."));
        }

        if (request.Name is { Length: 0 or > MaxNameLength })
        {
            errors.Add(new FieldError("body", "name", "invalid_format", $"A name is 1 to {MaxNameLength} characters; leave it out when you have none."));
        }

        return errors;
    }

    /// <summary>Signs in. A token that fails a check counts in <paramref name="limiter"/>.</summary>
    public async Task<Results<Created<UserTokensBody>, ProblemResult>> SignInAsync(HttpContext context, AnonymousProject project, string provider,
        IdTokenSignInRequest request, RejectionLimiter limiter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(limiter);
        var ip = tenant.ClientIp;
        if (await authLimits.CheckAsync(project.ProjectId, Security.AuthLimitNames.SignInPerIp, null, ip, null, cancellationToken).ConfigureAwait(false) is { } limited)
        {
            Count(provider, "limited");
            return limited;
        }

        if (!limiter.Allows(ip))
        {
            Count(provider, "limited");
            return EmailLinkFlow.Limited(limiter);
        }

        // The settings and, from the token's claims, the user this sign in acts as: one read with no lock.
        OAuthProvider? settings;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await SigningKeyJobs.UseProjectAsync(connection, transaction, project.ProjectId, cancellationToken).ConfigureAwait(false);
            settings = await OAuthProviderStore.ReadAsync(connection, transaction, project.ProjectId, provider, forUpdate: false, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (settings is not { Enabled: true })
        {
            Count(provider, "refused");
            return OAuthFlowAnswers.Disabled(provider);
        }

        var check = await providers.CheckNativeAsync(settings, request.IdToken, request.Nonce, request.Name, cancellationToken).ConfigureAwait(false);
        if (check.Unavailable is not null)
        {
            return OAuthFlowAnswers.Unavailable(provider);
        }

        if (check.Claims is not { } claims)
        {
            return Invalid(limiter, project.ProjectId, provider, check.FailedCheck ?? IdTokenCheck.Signature);
        }

        UserId? existing;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await SigningKeyJobs.UseProjectAsync(connection, transaction, project.ProjectId, cancellationToken).ConfigureAwait(false);
            existing = await OAuthIdentityStep.FindActorAsync(connection, transaction, provider, claims, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        // The actor is set once per request, so it is chosen first; then the signing key in a transaction of its own.
        var actorId = existing ?? UserId.New();
        PasswordFlow.ActAs(tenant, project, actorId);
        if (!await starter.EnsureSigningKeyAsync(project.ProjectId, project.OrganizationId, cancellationToken).ConfigureAwait(false))
        {
            return SessionStarter.ProjectGone(project.ProjectId);
        }

        var now = time.GetUtcNow();
        await using var main = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await main.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(main, tx, project.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(main, tx, project.ProjectId, cancellationToken).ConfigureAwait(false))
        {
            return SessionStarter.ProjectGone(project.ProjectId);
        }

        // Lock order: the used token, then the identity and the user in the step. A parallel sign in with the same token
        // waits here on the first one's row and then finds it.
        if (!await UsedIdTokenStore.TryRecordAsync(main, tx, project.ProjectId, IdTokenCheck.TokenHash(request.IdToken), provider, check.ExpiresAt, now,
            cancellationToken).ConfigureAwait(false))
        {
            return Invalid(limiter, project.ProjectId, provider, IdTokenCheck.Used);
        }

        var result = await step.RunAsync(main, tx, project, provider, claims, request.CreateUser ?? true, actorId, existing is not null, now, cancellationToken)
            .ConfigureAwait(false);
        switch (result)
        {
            case IdentityStepResult.SignedIn signedIn:
                var created = await step.FinishAsync(context, main, tx, project, provider, signedIn, ip, now, cancellationToken).ConfigureAwait(false);
                Count(provider, "success");
                return created;
            case IdentityStepResult.Refused refused:
                // Nothing is recorded: the transaction rolls back, so the same token answers the same refusal again.
                step.Count(provider, refused.Result);
                Count(provider, "refused");
                return refused.Problem;
            default:
                return step.Raced(provider);
        }
    }

    private static bool IsNonceCharacter(char c) => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '~' or '-';

    // A token that failed a check: one code, the check's name as the detail, counted in the address limiter.
    private ProblemResult Invalid(RejectionLimiter limiter, ProjectId projectId, string provider, string failedCheck)
    {
        limiter.Rejected(tenant.ClientIp);
        Count(provider, "invalid");
        if (!dryRun.Active)
        {
            LogInvalid(logger, provider, projectId, failedCheck);
        }

        return AuthErrors.IdTokenInvalid.Problem(failedCheck);
    }

    private void Count(string provider, string outcome)
    {
        if (!dryRun.Active)
        {
            metrics.IdTokenSignIn(provider, outcome);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Refused a {Provider} ID token in the project {ProjectId}: the {Check} check failed")]
    private static partial void LogInvalid(ILogger logger, string provider, ProjectId projectId, string check);
}

/// <summary>
/// <c>auth.used_id_tokens</c> (spec 0025, AC-3): the SHA-256 of every native ID token that signed in, kept until the
/// token expires so it works once. Raw Npgsql in the caller's transaction under the project's wall. The rows write no
/// event (a named exception, riding on the sign in's <c>user_session.created</c>); the daily trim removes them.
/// </summary>
internal static class UsedIdTokenStore
{
    /// <summary>Records the token; <see langword="false"/> when the project already recorded it.</summary>
    public static async Task<bool> TryRecordAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, byte[] tokenHash, string provider,
        DateTimeOffset expiresAt, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO auth.used_id_tokens (project_id, token_hash, provider, expires_at, created_at) VALUES ($1, $2, $3, $4, $5)
            ON CONFLICT (project_id, token_hash) DO NOTHING
            """, connection, transaction);
        command.Parameters.Add(UserSessionRows.Uuid(projectId.Value));
        command.Parameters.Add(new NpgsqlParameter { Value = tokenHash, NpgsqlDbType = NpgsqlDbType.Bytea });
        command.Parameters.Add(OAuthProviderStore.Text(provider));
        command.Parameters.Add(UserSessionRows.Time(expiresAt));
        command.Parameters.Add(UserSessionRows.Time(now));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }
}
