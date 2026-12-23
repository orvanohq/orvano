using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Secrets;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Auth.EmailLinks;
using Orvano.Modules.Auth.PasswordSignIn;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Auth.OAuth;

/// <summary>Someone starting a Google or Apple sign in, in the project in <c>Orvano-Project</c>.</summary>
internal sealed class StartOAuthRequest
{
    /// <summary>
    /// The page of your app the sign in ends on, on the origin of one of the project's web platforms, <c>https</c> or a
    /// loopback host; or, for a mobile app, <c>&lt;scheme&gt;://&lt;host&gt;</c> whose scheme is the identifier of one of
    /// the project's <c>ios</c> or <c>android</c> platforms (spec 0025). Orvano sends the browser there with
    /// <c>orvano_token</c> and <c>orvano_action=oauth</c>, or <c>orvano_error</c> when the sign in failed.
    /// </summary>
    [Required]
    public required string RedirectUrl { get; init; }

    /// <summary>The PKCE challenge of a verifier only your page holds: <c>BASE64URL(SHA256(verifier))</c>, 43 characters.</summary>
    [Required]
    public required string CodeChallenge { get; init; }

    /// <summary>Optional: <c>S256</c>, the only method and the default.</summary>
    public string? CodeChallengeMethod { get; init; }

    /// <summary>
    /// Optional, <see langword="true"/> when absent. Whether the sign in may create a user when no user has the account
    /// or its email. With <see langword="false"/>, such a sign in answers <c>auth.oauth_no_account</c>.
    /// </summary>
    public bool? CreateUser { get; init; }
}

/// <summary>Where to send the browser to sign in. The address holds a one time secret: open it, never log or share it.</summary>
/// <param name="AuthorizationUrl">The provider's sign in page for this sign in; <see langword="null"/> in a dry run.</param>
/// <param name="ExpiresAt">When this sign in stops working if the person has not come back from the provider.</param>
internal sealed record OAuthStartBody(string? AuthorizationUrl, DateTimeOffset ExpiresAt);

/// <summary>
/// <c>auth.start_oauth</c> (spec 0022, AC-3 and AC-4): stores a flow holding only the hash of a new state and answers
/// the provider's sign in address. Tagged <c>client</c>, anonymous, acting in the project in <c>Orvano-Project</c>.
/// </summary>
internal static class OAuthStartEndpoint
{
    public static void Map(RouteGroupBuilder auth)
    {
        auth.MapPost("/oauth/{provider}", StartAsync)
            .AllowAnonymous()
            .RequiresProject()
            .WithSecretResponse()
            .WithName("auth.start_oauth")
            .WithSummary("Start a Google or Apple sign in: answers the provider's sign in address for this browser. Send the browser there; the provider sends it back through Orvano to redirect_url with a one time code, which auth.sign_in_with_oauth swaps for a session with the PKCE verifier.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AuthErrors.OAuthProviderDisabled, AuthErrors.OAuthProviderUnavailable, AuthErrors.RateLimited);
    }

    private static async Task<Results<Ok<OAuthStartBody>, ProblemResult>> StartAsync(
        [FromRoute(Name = "provider")] string provider,
        StartOAuthRequest request,
        HttpContext context,
        TenantContextHolder tenant,
        NpgsqlDataSource database,
        IProjectDirectory projects,
        ProviderClient providers,
        OAuthGate gate,
        IKeyedHash keyedHash,
        IdempotencyClaim idempotency,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        [FromKeyedServices(RejectionLimiter.UserTokens)] RejectionLimiter limiter,
        IOptions<AuthOptions> options,
        AuthMetrics metrics,
        TimeProvider time,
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

        var errors = new List<FieldError>();
        if (!RedirectLink.TryCheck(request.RedirectUrl, projects, project.ProjectId, out var page, out var refusal, allowAppScheme: true))
        {
            errors.Add(new FieldError("body", "redirect_url", refusal.Code, refusal.Reason));
        }
        else if (page.Scheme == Uri.UriSchemeHttp && !DiscoveryRules.IsLoopback(page))
        {
            errors.Add(new FieldError("body", "redirect_url", "insecure_origin", "A sign in may end only on an https page, or on http at localhost while you develop."));
        }

        if (!PkceChallenge.IsChallenge(request.CodeChallenge))
        {
            errors.Add(new FieldError("body", "code_challenge", "invalid_format", "Send BASE64URL(SHA256(verifier)) of a random verifier: 43 characters from A-Z, a-z, 0-9, - and _."));
        }

        if (request.CodeChallengeMethod is not null and not PkceChallenge.S256)
        {
            errors.Add(new FieldError("body", "code_challenge_method", "invalid_value", "The only method is S256."));
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        OAuthProvider? settings;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await SigningKeyJobs.UseProjectAsync(connection, transaction, project.ProjectId, cancellationToken).ConfigureAwait(false);
            settings = await OAuthProviderStore.ReadAsync(connection, transaction, project.ProjectId, name, forUpdate: false, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (settings is not { Enabled: true })
        {
            return OAuthFlowAnswers.Disabled(name);
        }

        var (document, _) = await providers.DiscoverAsync(name, cancellationToken).ConfigureAwait(false);
        if (document is null)
        {
            return OAuthFlowAnswers.Unavailable(name);
        }

        if (await gate.CheckAsync(project.ProjectId, name, tenant.ClientIp, cancellationToken).ConfigureAwait(false) is { } limited)
        {
            return limited;
        }

        var now = time.GetUtcNow();
        var state = EmailToken.Generate();
        var settingsOAuth = options.Value.OAuth;
        var flow = new OAuthFlow(state.Hash, project.ProjectId, name, request.RedirectUrl, request.CodeChallenge, OAuthCallbackUrl.For(settingsOAuth, context.Request, name),
            request.CreateUser ?? true, now, now + settingsOAuth.FlowLifetime, null, null, null, null, null, null);
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await SigningKeyJobs.UseProjectAsync(connection, transaction, project.ProjectId, cancellationToken).ConfigureAwait(false);
            if (!await projects.HoldAsync(connection, transaction, project.ProjectId, cancellationToken).ConfigureAwait(false))
            {
                return SessionStarter.ProjectGone(project.ProjectId);
            }

            await OAuthFlowStore.InsertAsync(connection, transaction, flow, cancellationToken).ConfigureAwait(false);
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        }

        if (dryRun.Active)
        {
            return TypedResults.Ok(new OAuthStartBody(null, flow.ExpiresAt));
        }

        limiter.RememberIssued(state.Hash);
        metrics.OAuthFlowStarted(name);
        var parameters = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = settings.ClientId,
            ["redirect_uri"] = flow.CallbackUrl,
        };
        if (name == OAuthProviderNames.Apple)
        {
            parameters["response_mode"] = "form_post";
            parameters["scope"] = "name email";
        }
        else
        {
            parameters["scope"] = "openid email profile";
        }

        parameters["state"] = state.Reveal();
        parameters["nonce"] = PkceChallenge.NonceFor(keyedHash, state);
        if (name == OAuthProviderNames.Google)
        {
            parameters["code_challenge"] = PkceChallenge.ChallengeOf(PkceChallenge.VerifierFor(keyedHash, state));
            parameters["code_challenge_method"] = PkceChallenge.S256;
        }

        return TypedResults.Ok(new OAuthStartBody(QueryHelpers.AddQueryString(document.AuthorizationEndpoint, parameters), flow.ExpiresAt));
    }
}

/// <summary>The answers the OAuth flows share (spec 0022).</summary>
internal static class OAuthFlowAnswers
{
    /// <summary>The <c>orvano_action</c> of the redirect back to the app.</summary>
    public const string Action = "oauth";

    public static ProblemResult Disabled(string provider) =>
        AuthErrors.OAuthProviderDisabled.Problem($"The project has no {provider} sign in settings, or they are turned off.");

    public static ProblemResult Unavailable(string provider) =>
        AuthErrors.OAuthProviderUnavailable.Problem($"Orvano could not read {provider}'s sign in configuration.").WithHeader("Retry-After", ProviderClient.RetryAfter);

    public static ProblemResult CodeInvalid() =>
        AuthErrors.OAuthCodeInvalid.Problem("The sign in code is not valid.");
}
