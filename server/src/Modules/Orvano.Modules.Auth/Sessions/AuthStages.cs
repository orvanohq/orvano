using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Sessions;

/// <summary>Marks the claim and sign in: they identify the person themselves, and get the <c>Origin</c> check (spec 0010).</summary>
internal sealed class SignsInMetadata
{
    public static readonly SignsInMetadata Instance = new();
}

/// <summary>
/// Marks an anonymous change that must not read the session cookie (spec 0024, password recovery): <c>Identify</c>
/// skips it, so a signed in browser needs no CSRF token, and <c>Authorize</c> gives it the <c>Origin</c> check.
/// </summary>
internal sealed class IgnoresSessionMetadata
{
    public static readonly IgnoresSessionMetadata Instance = new();
}

/// <summary>Marks an endpoint whose <c>Origin</c> check accepts the public URL's origin, not the request's own (spec 0024).</summary>
internal sealed class PublicOriginMetadata
{
    public static readonly PublicOriginMetadata Instance = new();
}

internal static class AuthEndpointConventions
{
    public static TBuilder SignsIn<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder => builder.WithMetadata(SignsInMetadata.Instance);

    public static TBuilder IgnoresSession<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder => builder.WithMetadata(IgnoresSessionMetadata.Instance);

    public static TBuilder ChecksPublicOrigin<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder => builder.WithMetadata(PublicOriginMetadata.Instance);
}

/// <summary>
/// The endpoint facts both stages read. They act only on a request matched to a real <c>/v1</c> endpoint: one whose
/// request path or route pattern is under <c>/v1</c>, in any case. A <c>/v1</c> route with no surface tag has a
/// <see langword="null"/> <see cref="Surface"/> and is denied like any secured endpoint, never skipped.
/// </summary>
internal readonly record struct V1Endpoint(Endpoint Endpoint, ApiSurface? Surface)
{
    public bool IsAnonymous => Endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null;

    public bool SignsIn => Endpoint.Metadata.GetMetadata<SignsInMetadata>() is not null;

    public bool IgnoresSession => Endpoint.Metadata.GetMetadata<IgnoresSessionMetadata>() is not null;

    /// <summary>The endpoint also serves guests (spec 0030): no cookie is read, and no caller is allowed through.</summary>
    public bool AllowsGuests => Endpoint.Metadata.GetMetadata<AllowsGuestsMetadata>() is not null;

    public bool ChecksPublicOrigin => Endpoint.Metadata.GetMetadata<PublicOriginMetadata>() is not null;

    public bool RequiresSession => Endpoint.Metadata.GetMetadata<RequiresSessionMetadata>() is not null;

    /// <summary>A <c>.RequiresSession()</c> endpoint a CLI login may call too (spec 0031).</summary>
    public bool AllowsCliLogin => Endpoint.Metadata.GetMetadata<AllowsCliLoginMetadata>() is not null;

    /// <summary>An endpoint a CLI login may never call, whatever its role (spec 0063).</summary>
    public bool RefusesCliLogin => Endpoint.Metadata.GetMetadata<RefusesCliLoginMetadata>() is not null;

    /// <summary>The lowest role the endpoint allows, or <see langword="null"/> when it carries no role mark.</summary>
    public ApiRole? RequiredRole => Endpoint.Metadata.GetMetadata<RequiresRoleMetadata>()?.Role;

    /// <summary>The scope mark, when the endpoint carries one (spec 0013).</summary>
    public RequiresScopeMetadata? RequiredScope => Endpoint.Metadata.GetMetadata<RequiresScopeMetadata>();

    public bool NoScope => Endpoint.Metadata.GetMetadata<NoScopeMetadata>() is not null;

    /// <summary>The agent mark, when the <c>management</c> endpoint is open to agent tokens (spec 0033).</summary>
    public AllowsAgentsMetadata? AllowsAgents => Endpoint.Metadata.GetMetadata<AllowsAgentsMetadata>();

    /// <summary>The endpoint is <c>agent_token.revoke_current</c>, the one change an agent may always make (spec 0033).</summary>
    public bool AgentSelfRevoke => Endpoint.Metadata.GetMetadata<AgentSelfRevokeMetadata>() is not null;

    /// <summary>An endpoint no agent token may call, whatever its scopes (spec 0097, SR-01).</summary>
    public bool RefusesAgents => Endpoint.Metadata.GetMetadata<RefusesAgentsMetadata>() is not null;

    // Routing's own 405 endpoint is no RouteEndpoint and carries no surface: it passes, so spec 0006's answer stays.
    public static V1Endpoint? Of(HttpContext context) =>
        ApiPaths.MatchedV1Endpoint(context) is { } endpoint
            ? new V1Endpoint(endpoint, endpoint.Metadata.GetMetadata<SurfaceMetadata>()?.Surface)
            : null;
}

/// <summary>
/// Stage 6 (spec 0010, "Identify"): reads the session cookie and sets the caller. Skips a caller already set (the test
/// stage), the claim and sign in, and an anonymous <c>GET</c>; a failed lookup on an anonymous endpoint counts as no
/// caller, so the contract and the setup status keep answering while the database is down.
/// </summary>
internal sealed partial class IdentifyStage(RequestDelegate next, SessionTokens tokens, IMembershipDirectory members, [FromKeyedServices(RejectionLimiter.Cookies)] RejectionLimiter rejectedCookies, ConsoleHost hosts, TimeProvider time, ILogger<IdentifyStage> logger)
{
    public async Task InvokeAsync(HttpContext context, TenantContextHolder tenant)
    {
        // Spec 0105, AC-7: when the console has its own host, a session cookie counts only there. One left on the API host
        // from before the split signs nobody in.
        if (V1Endpoint.Of(context) is not { } endpoint || hosts.Of(context) is HostKind.Api || SessionCookie.Read(context.Request) is not { } cookie)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        // Any answer other than 2xx to a request whose cookie was rejected clears it, here or in the sign in handlers.
        context.Response.OnStarting(() =>
        {
            if (context.Features.Get<CookieRejectedFeature>() is not null && context.Response.StatusCode is < 200 or >= 300)
            {
                SessionCookie.Clear(context.Response);
            }

            return Task.CompletedTask;
        });

        if (tenant.IsSet || endpoint.SignsIn || endpoint.IgnoresSession || endpoint.AllowsGuests || (endpoint.IsAnonymous && HttpMethods.IsGet(context.Request.Method)))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        // Too many rejected cookies from this address in the last minute: do not look this one up (could not check).
        var credential = System.Text.Encoding.UTF8.GetBytes(cookie);
        if (!rejectedCookies.Allows(tenant.ClientIp, credential))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var now = time.GetUtcNow();
        ValidSession? session;
        AccountMembership? membership = null;
        try
        {
            session = await tokens.FindValidAsync(cookie, now, context.RequestAborted).ConfigureAwait(false);
            if (session is not null)
            {
                membership = await members.FindByAccountAsync(session.AccountId, context.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (IsDatabaseFailure(exception))
        {
            if (!endpoint.IsAnonymous)
            {
                var level = DatabaseFailures.LevelOf(exception);
                LogLookupFailed(logger, level, exception);
                throw new ApiException(PlatformErrors.ServiceUnavailable, "The session could not be checked.",
                    headers: new Dictionary<string, string> { [ApiHeaders.RetryAfter] = "5" });
            }

            // Could not check is not rejected: an outage must not clear a cookie that may well be valid.
            await next(context).ConfigureAwait(false);
            return;
        }

        if (session is null)
        {
            rejectedCookies.Rejected(tenant.ClientIp, credential);
            context.Features.Set(CookieRejectedFeature.Instance);
            await next(context).ConfigureAwait(false);
            return;
        }

        rejectedCookies.Remember(credential);
        tenant.Set(new Actor(ActorType.Account, session.AccountId.Value, session.Name), membership?.OrganizationId);
        context.Features.Set(new SessionCaller(session));
        if (membership is not null)
        {
            // Spec 0011: the role in force is the membership read on this request; nothing caches it.
            if (ApiRoles.TryParse(membership.Role, out var role))
            {
                context.Features.Set(new CallerRole(role));
            }
            else
            {
                LogUnknownRole(logger, membership.MemberId.ToString());
            }
        }

        try
        {
            await tokens.TouchIfStaleAsync(session, now, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsDatabaseFailure(exception))
        {
            LogTouchFailed(logger, exception);
        }

        await next(context).ConfigureAwait(false);
    }

    internal static bool IsDatabaseFailure(Exception exception) => DatabaseFailures.IsTransient(exception);

    [LoggerMessage(Message = "A session could not be checked; answering service.unavailable")]
    private static partial void LogLookupFailed(ILogger logger, LogLevel level, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A session's last use could not be recorded")]
    private static partial void LogTouchFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "The member {MemberId} holds a role Orvano does not know; treating the caller as holding no role")]
    private static partial void LogUnknownRole(ILogger logger, string memberId);
}

/// <summary>
/// Stage 8 (spec 0010, "Authorize"): the <c>Origin</c> and CSRF checks for session callers and the sign in endpoints,
/// then deny by default: a non anonymous endpoint needs a caller, a key reaches only <c>client</c> and <c>server</c>
/// endpoints, a user token only <c>client</c> ones (spec 0016), a session caller only <c>management</c> endpoints, and <c>/v1/account</c> endpoints need a session caller. Then the role steps of spec 0011: a role marked
/// <c>management</c> endpoint needs a <see cref="CallerRole"/> at or above its mark (and never a viewer on a change),
/// and a <c>management</c> endpoint with no access mark at all is refused.
/// </summary>
internal sealed partial class AuthorizeStage(RequestDelegate next, IOptions<AuthOptions> options, PublicUrl publicUrl, AuthMetrics metrics, ILogger<AuthorizeStage> logger)
{
    public const string CsrfHeader = ApiHeaders.Csrf;

    private static readonly IReadOnlyDictionary<string, string> Challenge = new Dictionary<string, string> { ["WWW-Authenticate"] = "Bearer" };

    public async Task InvokeAsync(HttpContext context, TenantContextHolder tenant)
    {
        if (V1Endpoint.Of(context) is not { } endpoint)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var request = context.Request;
        var writer = ProblemWriter.For(context);
        var caller = context.Features.Get<SessionCaller>();
        var unsafeMethod = ApiPaths.IsMutating(request.Method);

        if (unsafeMethod && (caller is not null || endpoint.SignsIn || endpoint.IgnoresSession))
        {
            // Spec 0024: the console account links open at the console address, so their changes come from its origin.
            var expected = endpoint.ChecksPublicOrigin ? publicUrl.ConsoleOrigin : OriginRules.Of(request.Scheme, request.Host.Value ?? "");
            if (request.Headers.Origin is { Count: > 0 } origins)
            {
                var sent = origins.ToString();
                var normalized = OriginRules.Normalize(sent);
                if (normalized is null || (normalized != expected && !AllowedOrigins().Contains(normalized)))
                {
                    await RefuseAsync(context, writer, "origin", request.Path,
                        $"The request came from the origin '{Shorten(sent)}', but this server is '{expected}'.",
                        request.IsHttps ? null : "This server sees itself as plain HTTP. Behind a proxy, set Api:TrustedProxies so Orvano trusts its X-Forwarded-Proto header.").ConfigureAwait(false);
                    return;
                }
            }

            if (request.Headers["Sec-Fetch-Site"] is { Count: > 0 } site && site.ToString() is not ("same-origin" or "none"))
            {
                await RefuseAsync(context, writer, "fetch_site", request.Path,
                    site.ToString() == "same-site"
                        ? "The browser marked the request as same-site (Sec-Fetch-Site): it came from another site on this domain, not from this server's own pages."
                        : $"The browser marked the request as {Shorten(site.ToString())} (Sec-Fetch-Site): it came from another site.", null).ConfigureAwait(false);
                return;
            }
        }

        if (unsafeMethod && caller is not null && !SessionTokens.CsrfMatches(request.Headers[CsrfHeader] is { Count: 1 } csrf ? csrf.ToString() : null, caller.Session.CsrfToken))
        {
            await RefuseAsync(context, writer, "header", request.Path,
                $"A change made with a console session needs the {CsrfHeader} header from GET /v1/account/session.", null).ConfigureAwait(false);
            return;
        }

        if (endpoint.IsAnonymous)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        if (!tenant.IsSet)
        {
            // Spec 0013: a credential sent and refused in Identify answers its own error, not auth.required.
            if (context.Features.Get<RejectedCredential>() is { } rejected)
            {
                var headers = new Dictionary<string, string>(rejected.Headers ?? new Dictionary<string, string>());
                if (rejected.Error.Status == StatusCodes.Status401Unauthorized)
                {
                    headers["WWW-Authenticate"] = "Bearer error=\"invalid_token\"";
                }

                await writer.WriteAsync(context, rejected.Error, rejected.Detail, headers: headers).ConfigureAwait(false);
                return;
            }

            // Spec 0030: with no credential at all, an endpoint that allows guests runs for a guest.
            if (endpoint.AllowsGuests)
            {
                await next(context).ConfigureAwait(false);
                return;
            }

            await writer.WriteAsync(context, PlatformErrors.AuthRequired, "This call needs a signed in caller.", headers: Challenge).ConfigureAwait(false);
            return;
        }

        var actorType = tenant.Actor.Type;
        if (actorType == ActorType.ApiKey && endpoint.Surface is not (ApiSurface.Client or ApiSurface.Server))
        {
            await writer.WriteAsync(context, PlatformErrors.AuthForbidden,
                "An API key may call only client and server endpoints. Management calls need a console session.").ConfigureAwait(false);
            return;
        }

        // Spec 0062, AC-7: a function key is a server key of its project, so it never reaches management endpoints.
        if (actorType == ActorType.Function && endpoint.Surface is not (ApiSurface.Client or ApiSurface.Server))
        {
            await writer.WriteAsync(context, PlatformErrors.AuthForbidden,
                "A function key may call only client and server endpoints. Management calls need a console session.").ConfigureAwait(false);
            return;
        }

        // Spec 0033: an agent token. Its steps run here, before the session step, so it never gets that step's wording.
        var agent = actorType == ActorType.Agent;
        if (agent)
        {
            if (context.CallerScopesOf() is null)
            {
                // The agent stage always sets the scopes; without them the check fails closed, never open.
                LogAgentWithoutScopes(logger, request.Path.Value ?? "");
                await writer.WriteAsync(context, PlatformErrors.AuthForbidden, "This agent token carries no scope list, so it may call nothing.").ConfigureAwait(false);
                return;
            }

            // Spec 0097: SR-01 adds .RefusesAgents(), and SR-10 an untagged /v1 route, which every other caller is refused on too.
            if (endpoint.RequiresSession
                || endpoint.RefusesAgents
                || (endpoint.Surface is null && endpoint.Endpoint is RouteEndpoint)
                || (endpoint.Surface == ApiSurface.Management && endpoint.AllowsAgents is null))
            {
                await writer.WriteAsync(context, PlatformErrors.AuthForbidden, AgentNotAllowed).ConfigureAwait(false);
                return;
            }

            if (context.Request.RouteValues.TryGetValue("project_id", out var routeProject)
                && routeProject is string routeText
                && ProjectId.TryParse(routeText, null, out var routeId)
                && routeId != tenant.ProjectId)
            {
                await writer.WriteAsync(context, ProjectErrors.ProjectNotFound, $"No project of your organization has the ID {routeId}.").ConfigureAwait(false);
                return;
            }
        }

        // Spec 0016: an end user's access token reaches only client endpoints.
        if (actorType == ActorType.User && endpoint.Surface != ApiSurface.Client)
        {
            await writer.WriteAsync(context, PlatformErrors.AuthForbidden,
                "A user token may call only client endpoints. Server endpoints need an API key, management endpoints a console session.").ConfigureAwait(false);
            return;
        }

        var scopes = context.CallerScopesOf();
        if (actorType is ActorType.ApiKey or ActorType.Function && scopes is null)
        {
            // The key stage always sets the scopes; without them the check fails closed, never open.
            LogKeyWithoutScopes(logger, request.Path.Value ?? "");
            await writer.WriteAsync(context, PlatformErrors.AuthForbidden, "This key carries no scope list, so it may call nothing.").ConfigureAwait(false);
            return;
        }

        if (caller is not null && endpoint.Surface != ApiSurface.Management)
        {
            await writer.WriteAsync(context, PlatformErrors.AuthForbidden, "A console session may call only management endpoints.").ConfigureAwait(false);
            return;
        }

        // Spec 0031: a CLI login is the console in a terminal: management endpoints only, and of /v1/account only its
        // own session. It sends no cookie, so the CSRF and Origin steps above never apply to it.
        var cli = context.Features.Get<CliLogins.CliCaller>();
        if (cli is not null && endpoint.Surface != ApiSurface.Management)
        {
            await writer.WriteAsync(context, PlatformErrors.AuthForbidden, "A CLI login may call only management endpoints.").ConfigureAwait(false);
            return;
        }

        if (endpoint.RequiresSession && cli is not null && !endpoint.AllowsCliLogin)
        {
            await writer.WriteAsync(context, PlatformErrors.AuthForbidden, "A CLI login may not call this endpoint. Use the console.").ConfigureAwait(false);
            return;
        }

        if (endpoint.RefusesCliLogin && cli is not null)
        {
            await writer.WriteAsync(context, PlatformErrors.AuthForbidden, "Approve this in the console in your browser.").ConfigureAwait(false);
            return;
        }

        if (endpoint.RequiresSession && caller is null && cli is null)
        {
            await writer.WriteAsync(context, PlatformErrors.AuthForbidden, "Only a person signed in to the console may call this endpoint.").ConfigureAwait(false);
            return;
        }

        if (endpoint.Surface == ApiSurface.Management)
        {
            if (endpoint.RequiredRole is { } required)
            {
                if (context.CallerRoleOf() is not { } held)
                {
                    await writer.WriteAsync(context, PlatformErrors.AuthForbidden, "This call needs a member of the organization.").ConfigureAwait(false);
                    return;
                }

                if (held < required || (held == ApiRole.Viewer && unsafeMethod))
                {
                    var needed = (held == ApiRole.Viewer && required == ApiRole.Viewer ? ApiRole.Developer : required).ToName();
                    var holds = held.ToName();
                    metrics.RoleDenied(needed);
                    LogRoleDenied(logger, request.Path.Value ?? "", needed, holds);
                    await writer.WriteAsync(context, AuthErrors.RoleRequired, agent
                        ? $"This call needs the {needed} role or higher, and the person who issued this agent token is a {holds}."
                        : $"This call needs the {needed} role or higher, and you are a {holds}.").ConfigureAwait(false);
                    return;
                }
            }
            else if (!endpoint.RequiresSession)
            {
                // RoleCoverageTests stops a build with an unmarked management endpoint; this is the runtime backstop.
                LogUnmarked(logger, (endpoint.Endpoint as RouteEndpoint)?.RoutePattern.RawText ?? request.Path.Value ?? "");
                await writer.WriteAsync(context, PlatformErrors.AuthForbidden, "This endpoint declares no access rule, so nobody may call it.").ConfigureAwait(false);
                return;
            }
        }

        // Spec 0033, AC-11: on any surface, an agent whose issuer is now a viewer makes no change but its own revoke.
        if (agent && unsafeMethod && !endpoint.AgentSelfRevoke && context.CallerRoleOf() is not ApiRole.Developer and not ApiRole.Admin)
        {
            var holds = context.CallerRoleOf()?.ToName() ?? "not a member";
            metrics.RoleDenied(ApiRoles.Developer);
            LogRoleDenied(logger, request.Path.Value ?? "", ApiRoles.Developer, holds);
            await writer.WriteAsync(context, AuthErrors.RoleRequired,
                $"This call needs the developer role or higher, and the person who issued this agent token is a {holds}.").ConfigureAwait(false);
            return;
        }

        // Spec 0033: an agent on a management endpoint open to agents needs the mark's scope, if it names one.
        if (agent && endpoint.Surface == ApiSurface.Management && endpoint.AllowsAgents is { Scope: { } agentScope } && scopes is not null && !scopes.Contains(agentScope))
        {
            metrics.ScopeDenied(agentScope);
            LogScopeDenied(logger, request.Path.Value ?? "", agentScope);
            await writer.WriteAsync(context, AuthErrors.ScopeRequired,
                $"This call needs the scope {agentScope}, and this credential does not hold it.").ConfigureAwait(false);
            return;
        }

        // Spec 0013: the scope of a caller limited to scopes, on client and server endpoints.
        if (scopes is not null && endpoint.Surface is (ApiSurface.Client or ApiSurface.Server))
        {
            if (endpoint.RequiredScope is { } required)
            {
                if (!scopes.Contains(required.Scope))
                {
                    metrics.ScopeDenied(required.Scope);
                    LogScopeDenied(logger, request.Path.Value ?? "", required.Scope);
                    await writer.WriteAsync(context, AuthErrors.ScopeRequired,
                        $"This call needs the scope {required.Scope}, and this credential does not hold it.").ConfigureAwait(false);
                    return;
                }
            }
            else if (!endpoint.NoScope)
            {
                // ScopeCoverageTests stops a build with an unmarked client or server endpoint; this is the runtime backstop.
                LogUnscoped(logger, (endpoint.Endpoint as RouteEndpoint)?.RoutePattern.RawText ?? request.Path.Value ?? "");
                await writer.WriteAsync(context, PlatformErrors.AuthForbidden, "This endpoint declares no scope, so no key may call it.").ConfigureAwait(false);
                return;
            }
        }

        // Spec 0033, AC-14: last, a dry run only agent token changes nothing for real but its own revoke.
        if (agent && unsafeMethod && !endpoint.AgentSelfRevoke && context.AgentCallerOf() is { DryRunOnly: true } dryRunOnly && !DryRunHeader.IsSet(request))
        {
            metrics.AgentDryRunRefused();
            LogAgentDryRunRefused(logger, request.Path.Value ?? "", dryRunOnly.Id);
            await writer.WriteAsync(context, AccessErrors.AgentTokenDryRunOnly,
                $"The agent token {dryRunOnly.Id} may only dry run, and this {request.Method} does not carry Orvano-Dry-Run: true.").ConfigureAwait(false);
            return;
        }

        await next(context).ConfigureAwait(false);
    }

    private const string AgentNotAllowed = "An agent token may not call this endpoint. A person must do it in the console or the CLI.";

    private HashSet<string> AllowedOrigins() =>
        [.. options.Value.AllowedOrigins.Select(OriginRules.Normalize).OfType<string>()];

    private async Task RefuseAsync(HttpContext context, ProblemWriter writer, string reason, PathString path, string detail, string? hint)
    {
        metrics.CsrfRefused(reason);
        LogRefused(logger, reason, path.Value ?? "", detail);
        await writer.WriteAsync(context, AuthErrors.CsrfFailed, detail, hint).ConfigureAwait(false);
    }

    private static string Shorten(string text) => text.Length > 200 ? text[..200] : text;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused a change by the CSRF check ({Reason}) on {Path}: {Detail}")]
    private static partial void LogRefused(ILogger logger, string reason, string path, string detail);

    [LoggerMessage(Level = LogLevel.Information, Message = "Refused {Path}: it needs the {Required} role and the caller is a {Held}")]
    private static partial void LogRoleDenied(ILogger logger, string path, string required, string held);

    [LoggerMessage(Level = LogLevel.Error, Message = "The management endpoint {Route} carries no access mark (AllowAnonymous, RequiresSession or RequiresRole); refused")]
    private static partial void LogUnmarked(ILogger logger, string route);

    [LoggerMessage(Level = LogLevel.Information, Message = "Refused {Path}: it needs the scope {Scope} and the key does not hold it")]
    private static partial void LogScopeDenied(ILogger logger, string path, string scope);

    [LoggerMessage(Level = LogLevel.Error, Message = "The endpoint {Route} carries no scope mark (RequiresScope or RequiresNoScope); refused a key")]
    private static partial void LogUnscoped(ILogger logger, string route);

    [LoggerMessage(Level = LogLevel.Error, Message = "An agent token caller reached Authorize on {Path} with no scope list; refused")]
    private static partial void LogAgentWithoutScopes(ILogger logger, string path);

    [LoggerMessage(Level = LogLevel.Information, Message = "Refused {Path}: the agent token {AgentTokenId} may only dry run")]
    private static partial void LogAgentDryRunRefused(ILogger logger, string path, AgentTokenId agentTokenId);

    [LoggerMessage(Level = LogLevel.Error, Message = "An API key caller reached Authorize on {Path} with no scope list; refused")]
    private static partial void LogKeyWithoutScopes(ILogger logger, string path);
}
