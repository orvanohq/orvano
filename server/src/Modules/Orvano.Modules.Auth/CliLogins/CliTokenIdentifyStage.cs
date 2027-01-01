using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Auth.Sessions;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Auth.CliLogins;

/// <summary>
/// Stage 6, order 110, after the cookie stage (100) and before the user token (120) and key (150) stages (spec 0031,
/// "Request pipeline"): turns <c>Authorization: Bearer orl_…</c> into a CLI login caller. It answers nothing itself: a
/// refused token leaves a <see cref="RejectedCredential"/> (<c>auth.cli_token_invalid</c>) that <c>Authorize</c>
/// answers. A caller already set (the cookie wins), an anonymous endpoint and any other bearer pass untouched.
/// </summary>
internal sealed partial class CliTokenIdentifyStage(
    RequestDelegate next,
    CliSessionLookup lookup,
    IMembershipDirectory members,
    [FromKeyedServices(RejectionLimiter.CliTokens)] RejectionLimiter limiter,
    TimeProvider time,
    ILogger<CliTokenIdentifyStage> logger)
{
    private const string Bearer = "Bearer ";

    public async Task InvokeAsync(HttpContext context, TenantContextHolder tenant)
    {
        if (V1Endpoint.Of(context) is not { } endpoint || tenant.IsSet || endpoint.IsAnonymous || ReadToken(context.Request) is not { } text)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var clientIp = tenant.ClientIp;
        if (!CliToken.TryParse(text, out var token))
        {
            // A wrong form costs no database read, and the limiter neither checks nor counts it.
            Reject(context, "The Authorization header holds no valid CLI login token.");
            await next(context).ConfigureAwait(false);
            return;
        }

        if (!limiter.Allows(clientIp, token.Hash))
        {
            Reject(context, "This address sent too many CLI login tokens that do not exist; this one was not checked.");
            await next(context).ConfigureAwait(false);
            return;
        }

        var now = time.GetUtcNow();
        CliSession? session;
        AccountMembership? membership = null;
        try
        {
            session = await lookup.FindValidAsync(token, now, context.RequestAborted).ConfigureAwait(false);
            if (session is not null)
            {
                membership = await members.FindByAccountAsync(session.AccountId, context.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (IdentifyStage.IsDatabaseFailure(exception))
        {
            var level = DatabaseFailures.LevelOf(exception);
            LogLookupFailed(logger, level, exception);
            throw new ApiException(PlatformErrors.ServiceUnavailable, "The CLI login could not be checked.",
                headers: new Dictionary<string, string> { [ApiHeaders.RetryAfter] = "5" });
        }

        if (session is null)
        {
            limiter.Rejected(clientIp, token.Hash);
            Reject(context, "This CLI login ended or expired, or never existed. Run orvano login.");
            await next(context).ConfigureAwait(false);
            return;
        }

        limiter.Remember(token.Hash);
        tenant.Set(new Actor(ActorType.Account, session.AccountId.Value, session.Name), membership?.OrganizationId);
        context.Features.Set(new CliCaller(session));
        if (membership is not null && ApiRoles.TryParse(membership.Role, out var role))
        {
            // Spec 0011: the role in force is the membership read on this request; nothing caches it.
            context.Features.Set(new CallerRole(role));
        }

        try
        {
            await lookup.TouchIfStaleAsync(session, now, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception exception) when (IdentifyStage.IsDatabaseFailure(exception))
        {
            LogTouchFailed(logger, exception);
        }

        await next(context).ConfigureAwait(false);
    }

    /// <summary>
    /// The token of exactly one <c>Authorization</c> value of the form <c>Bearer orl_…</c> (the scheme in any case).
    /// Anything else belongs to other stages.
    /// </summary>
    internal static string? ReadToken(HttpRequest request)
    {
        if (request.Headers.Authorization is not { Count: 1 } values || values[0] is not { } value)
        {
            return null;
        }

        if (value.Length <= Bearer.Length || !value.StartsWith(Bearer, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var token = value[Bearer.Length..];
        return token.StartsWith(CliToken.Prefix, StringComparison.Ordinal) ? token : null;
    }

    private static void Reject(HttpContext context, string detail) =>
        context.Features.Set(new RejectedCredential(CredentialErrors.CliTokenInvalid, detail));

    [LoggerMessage(Message = "A CLI login could not be checked; answering service.unavailable")]
    private static partial void LogLookupFailed(ILogger logger, LogLevel level, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A CLI login's last use could not be recorded")]
    private static partial void LogTouchFailed(ILogger logger, Exception exception);
}
