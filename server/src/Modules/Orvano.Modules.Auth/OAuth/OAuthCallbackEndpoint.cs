using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Auth.EmailLinks;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.OAuth;

/// <summary>Names the logger of the OAuth callback.</summary>
internal sealed class OAuthCallbackLog;

/// <summary>
/// <c>GET</c> and <c>POST /auth/oauth/{provider}/callback</c> (spec 0022, AC-5 and AC-6): where Google (a query) and
/// Apple (a form post) send the browser back. It lives outside <c>/v1</c> and the contract, so no <c>/v1</c> stage runs:
/// it builds its own problem answers from <see cref="AuthErrors"/> and counts misses in the <c>"user_tokens"</c> limiter
/// itself. It finds its flow by the state hash through <c>auth.find_oauth_flow</c>, exchanges the code, checks the ID
/// token, leaves a one time code on the flow and sends the browser to the app's page with it. It writes no event.
/// </summary>
internal static partial class OAuthCallbackEndpoint
{
    /// <summary>The largest form body read; a larger one is a bad state.</summary>
    public const int MaxFormBytes = 64 * 1024;

    /// <summary>Maps the callback on the host's root, outside <c>/v1</c>.</summary>
    public static void Map(IEndpointRouteBuilder root)
    {
        root.MapMethods(OAuthCallbackUrl.Pattern, [HttpMethods.Get, HttpMethods.Post], CallbackAsync)
            .WithDisplayName("OAuth callback");
    }

    private static async Task<IResult> CallbackAsync(
        string provider,
        HttpContext context,
        NpgsqlDataSource database,
        IProjectDirectory projects,
        ProviderClient providers,
        CallbackTurns turns,
        ISecretProtector secrets,
        IKeyedHash keyedHash,
        [FromKeyedServices(RejectionLimiter.UserTokens)] RejectionLimiter limiter,
        IOptions<AuthOptions> options,
        AuthMetrics metrics,
        TimeProvider time,
        ILogger<OAuthCallbackLog> logger,
        CancellationToken cancellationToken)
    {
        NoStore(context);
        var ip = context.Connection.RemoteIpAddress;
        var known = OAuthProviderNames.TryParse(provider, out var name);
        var fields = await ReadFieldsAsync(context, cancellationToken).ConfigureAwait(false);
        var parsed = EmailToken.TryParse(fields?.State, out var state);
        var stateHash = parsed ? state!.Hash : [];
        if (!limiter.Allows(ip, stateHash))
        {
            return EmailLinkFlow.Limited(limiter);
        }

        if (!known || fields is null || state is null)
        {
            return StateInvalid(limiter, ip, stateHash, metrics, name);
        }

        var found = await OAuthFlowStore.FindProjectAsync(database, stateHash, cancellationToken).ConfigureAwait(false);
        if (found is not { } where || where.Provider != name)
        {
            return StateInvalid(limiter, ip, stateHash, metrics, name);
        }

        // A doubled callback waits for the first one, then finds the flow authorized or gone.
        using var turn = await turns.TakeAsync(stateHash, cancellationToken).ConfigureAwait(false);
        var projectId = where.ProjectId;
        var now = time.GetUtcNow();
        OAuthFlow flow;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
            {
                return StateInvalid(limiter, ip, stateHash, metrics, name);
            }

            var locked = await OAuthFlowStore.LockByStateAsync(connection, transaction, stateHash, cancellationToken).ConfigureAwait(false);
            if (locked is null || locked.IsAuthorized || locked.ExpiresAt <= now)
            {
                // An authorized flow is left as it is, so a refreshed or doubled callback never undoes the first one.
                return StateInvalid(limiter, ip, stateHash, metrics, name);
            }

            if (!RedirectLink.TryCheck(locked.RedirectUrl, projects, projectId, out _, out _, allowAppScheme: true))
            {
                // The page's web platform was removed since the start: nowhere safe to send the browser.
                await OAuthFlowStore.DeleteAsync(connection, transaction, stateHash, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                LogFailed(logger, projectId, name, "redirect_url_not_registered");
                return StateInvalid(limiter, ip, stateHash, metrics, name);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            flow = locked;
        }

        if (fields.Error is { } error || fields.Code is null)
        {
            var cancelled = fields.Error is "access_denied" or "user_cancelled_authorize";
            return await FailAsync(context, database, projects, metrics, logger, flow, cancelled ? AuthErrors.OAuthCancelled.Code : AuthErrors.OAuthFailed.Code,
                cancelled ? "cancelled" : "failed", fields.Error is null ? "code_missing" : "provider_error", cancellationToken).ConfigureAwait(false);
        }

        OAuthProvider? settings;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            settings = await OAuthProviderStore.ReadAsync(connection, transaction, projectId, name, forUpdate: false, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (settings is not { Enabled: true })
        {
            return await FailAsync(context, database, projects, metrics, logger, flow, AuthErrors.OAuthProviderDisabled.Code, "disabled", "provider_disabled", cancellationToken)
                .ConfigureAwait(false);
        }

        SecretValue secret;
        try
        {
            secret = await secrets.UnprotectAsync(SecretScope.ForProject(projectId), OAuthProviderNames.SecretPurpose(name), settings.Secret, name, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SecretProtectionException)
        {
            return await FailAsync(context, database, projects, metrics, logger, flow, AuthErrors.OAuthFailed.Code, "failed", "secret_unreadable", cancellationToken)
                .ConfigureAwait(false);
        }

        var exchange = await providers.ExchangeAsync(new ProviderExchangeRequest(settings, secret, fields.Code, flow.CallbackUrl,
            name == OAuthProviderNames.Google ? PkceChallenge.VerifierFor(keyedHash, state) : null, PkceChallenge.NonceFor(keyedHash, state), fields.User),
            cancellationToken).ConfigureAwait(false);
        if (exchange.Claims is not { } claims)
        {
            var failure = exchange.Failure!;
            return await FailAsync(context, database, projects, metrics, logger, flow,
                failure.Unavailable ? AuthErrors.OAuthProviderUnavailable.Code : AuthErrors.OAuthFailed.Code,
                failure.Unavailable ? "unavailable" : "failed", failure.Reason, cancellationToken).ConfigureAwait(false);
        }

        var code = EmailToken.Generate();
        now = time.GetUtcNow();
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
            {
                return StateInvalid(limiter, ip, stateHash, metrics, name);
            }

            var locked = await OAuthFlowStore.LockByStateAsync(connection, transaction, stateHash, cancellationToken).ConfigureAwait(false);
            if (locked is null || locked.IsAuthorized || locked.ExpiresAt <= now
                || !await OAuthFlowStore.AuthorizeAsync(connection, transaction, stateHash, code.Hash, claims, now, now + options.Value.OAuth.CodeLifetime, cancellationToken)
                    .ConfigureAwait(false))
            {
                return StateInvalid(limiter, ip, stateHash, metrics, name);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!RedirectLink.TryBuild(flow.RedirectUrl, projects, projectId, code, OAuthFlowAnswers.Action, out var link, out _, allowAppScheme: true))
        {
            // The platform went between the two checks: the code waits unused until it expires.
            return StateInvalid(limiter, ip, stateHash, metrics, name);
        }

        limiter.RememberIssued(code.Hash);
        metrics.OAuthCallback(name, "authorized");
        return SeeOther(context, link);
    }

    // A failure after the flow was found: delete it while it is still not authorized, log the reason, and send the
    // browser back to the app's page with the error.
    private static async Task<IResult> FailAsync(HttpContext context, NpgsqlDataSource database, IProjectDirectory projects, AuthMetrics metrics,
        ILogger logger, OAuthFlow flow, string errorCode, string result, string reason, CancellationToken cancellationToken)
    {
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await SigningKeyJobs.UseProjectAsync(connection, transaction, flow.ProjectId, cancellationToken).ConfigureAwait(false);
            await OAuthFlowStore.DeleteStartedAsync(connection, transaction, flow.StateHash, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        metrics.OAuthCallback(flow.Provider, result);
        LogFailed(logger, flow.ProjectId, flow.Provider, reason);
        return RedirectLink.TryBuildError(flow.RedirectUrl, projects, flow.ProjectId, OAuthFlowAnswers.Action, errorCode, out var link, allowAppScheme: true)
            ? SeeOther(context, link)
            : AuthErrors.OAuthStateInvalid.Problem("This sign in can no longer return to its page.");
    }

    private static ProblemResult StateInvalid(RejectionLimiter limiter, IPAddress? ip, byte[] stateHash, AuthMetrics metrics, string? provider)
    {
        limiter.Rejected(ip, stateHash);
        if (provider is not null)
        {
            metrics.OAuthCallback(provider, "state_invalid");
        }

        return AuthErrors.OAuthStateInvalid.Problem("This sign in was finished, replaced or is too old.");
    }

    private static IResult SeeOther(HttpContext context, string location)
    {
        context.Response.Headers.Location = location;
        return Results.StatusCode(StatusCodes.Status303SeeOther);
    }

    private static void NoStore(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
    }

    // The callback's fields: the query of a GET, the form of a POST (at most 64 KB). Null for a body that cannot be read.
    private static async Task<CallbackFields?> ReadFieldsAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var request = context.Request;
        if (HttpMethods.IsGet(request.Method))
        {
            return new CallbackFields(request.Query["state"], request.Query["code"], request.Query["error"], null);
        }

        if (!request.HasFormContentType || request.ContentLength is > MaxFormBytes)
        {
            return null;
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
        {
            size.MaxRequestBodySize = MaxFormBytes;
        }

        try
        {
            var form = await request.ReadFormAsync(new FormOptions { ValueLengthLimit = MaxFormBytes, ValueCountLimit = 32, KeyLengthLimit = 64, BufferBody = false },
                cancellationToken).ConfigureAwait(false);
            return new CallbackFields(form["state"], form["code"], form["error"], form["user"]);
        }
        catch (Exception exception) when (exception is InvalidDataException or BadHttpRequestException or IOException)
        {
            return null;
        }
    }

    private sealed record CallbackFields(string? State, string? Code, string? Error, string? User)
    {
        public CallbackFields(Microsoft.Extensions.Primitives.StringValues state, Microsoft.Extensions.Primitives.StringValues code,
            Microsoft.Extensions.Primitives.StringValues error, string? user)
            : this(Single(state), Single(code), Single(error), user)
        {
        }

        private static string? Single(Microsoft.Extensions.Primitives.StringValues values) =>
            values.Count == 1 && !string.IsNullOrEmpty(values[0]) ? values[0] : null;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A {Provider} sign in in the project {ProjectId} failed at the callback: {Reason}")]
    private static partial void LogFailed(ILogger logger, ProjectId projectId, string provider, string reason);
}
