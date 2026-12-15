using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.RateLimiting;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Functions.CallKeys;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Calls;

/// <summary>
/// The HTTP trigger (spec 0062, AC-2): any method on <c>/fn/{project}/{function}[/{**path}]</c>, the third route outside
/// <c>/v1</c>. No <c>/v1</c> stage acts on it; it runs its own steps in this order: the URI, header and <c>Content-Length</c>
/// caps, the credential (AC-3), the rate limit (AC-4), a CORS preflight (AC-21), the project, function, rule and target, the
/// depth, the in flight reservation, the body, the call.
/// </summary>
internal static class FnEndpoint
{
    public const string Prefix = "/fn";

    private const string Bearer = "Bearer ";

    /// <summary>Maps both patterns on the host's root.</summary>
    public static void Map(IEndpointRouteBuilder root)
    {
        ArgumentNullException.ThrowIfNull(root);
        root.Map(Prefix + "/{project}/{function}", HandleAsync).WithDisplayName("function call").CountsAsAppRequest();
        root.Map(Prefix + "/{project}/{function}/{**path}", HandleAsync).WithDisplayName("function call").CountsAsAppRequest();
    }

    private static async Task HandleAsync(HttpContext context)
    {
        var values = context.Request.RouteValues;
        var projectText = values["project"] as string;
        var name = values["function"] as string ?? "";
        if (!OrvanoId.TryParse<ProjectId>(projectText, out var projectId, out var idError))
        {
            await ProblemWriter.For(context).WriteAsync(context, IdProblems.For(OrvanoId.FindByType(typeof(ProjectId))!, "project", idError)).ConfigureAwait(false);
            return;
        }

        await CallAsync(context, projectId, name, PathAfter(context.Request, name), onDomain: false).ConfigureAwait(false);
    }

    /// <summary>
    /// The call steps <c>/fn</c> and a function's custom domain share (spec 0083, AC-10), in the order of AC-2. On a domain
    /// <paramref name="path"/> is the whole path, the <c>Cookie</c> header reaches the function, Orvano answers no
    /// preflight and adds no CORS header, and the answer keeps the function's cookies, security and CORS headers.
    /// </summary>
    internal static async Task CallAsync(HttpContext context, ProjectId projectId, string name, string path, bool onDomain)
    {
        var services = context.RequestServices;
        var settings = services.GetRequiredService<IOptions<FunctionsOptions>>().Value.Calls;
        var tenant = services.GetRequiredService<TenantContextHolder>();
        var writer = ProblemWriter.For(context);
        var request = context.Request;

        // The caps, before anything is read (AC-2).
        if (Encoding.UTF8.GetByteCount(path) > CallOptions.MaxPathBytes || request.QueryString.Value is { Length: > CallOptions.MaxQueryBytes })
        {
            await writer.WriteAsync(context, FunctionsErrors.UriTooLong, "The path after the function name may hold 1,024 bytes and the query 8,192.").ConfigureAwait(false);
            return;
        }

        if (!IsPlainPath(path))
        {
            await writer.WriteAsync(context, FunctionsErrors.CallInvalid, "The path holds a control character, a space, # or a backslash.").ConfigureAwait(false);
            return;
        }

        if (request.ContentLength > settings.MaxBodyBytes)
        {
            await writer.WriteAsync(context, FunctionsErrors.BodyTooLarge, $"A call's body may hold {settings.MaxBodyBytes} bytes.").ConfigureAwait(false);
            return;
        }

        // The credential (AC-3).
        var (caller, consumed, refusal) = await IdentifyAsync(context, projectId, tenant).ConfigureAwait(false);
        if (refusal is not null)
        {
            await refusal(writer).ConfigureAwait(false);
            return;
        }

        // The rate limit (AC-4), after the credential and before anything about the project is read.
        context.Features.Set(new FunctionCallRateLimit());
        if (!await services.GetRequiredService<IRateLimitGate>().TryEnterAsync(context).ConfigureAwait(false))
        {
            return;
        }

        var directory = services.GetRequiredService<IProjectDirectory>();
        if (!onDomain && CallCors.IsPreflight(request))
        {
            CallCors.AnswerPreflight(context, directory, projectId);
            return;
        }

        var project = await directory.FindAsync(projectId, context.RequestAborted).ConfigureAwait(false);
        if (project is null)
        {
            await WriteProblemAsync(context, writer, FunctionCalls.NotFound(name)).ConfigureAwait(false);
            return;
        }

        // Spec 0065, AC-1: the call is logged in the project it found.
        // Spec 0093, AC-5: and in the request's span, metric and log scope.
        RequestTelemetry.SetProject(context, projectId, guest: !tenant.IsSet);

        var calls = services.GetRequiredService<FunctionCalls>();
        var (call, problem) = await calls.PrepareAsync(projectId, name, caller!, CallTrigger.Http, context.RequestAborted).ConfigureAwait(false);
        if (problem is not null)
        {
            await WriteProblemAsync(context, writer, problem).ConfigureAwait(false);
            return;
        }

        using var reservation = services.GetRequiredService<CallBudget>().TryReserve(request.ContentLength ?? settings.MaxBodyBytes);
        if (reservation is null)
        {
            await WriteProblemAsync(context, writer, new CallProblem(FunctionsErrors.CallBusy, "This server holds as many call bodies as it may.", null, 1))
                .ConfigureAwait(false);
            return;
        }

        var body = await ReadBodyAsync(request, settings.MaxBodyBytes, context.RequestAborted).ConfigureAwait(false);
        if (body is null)
        {
            await writer.WriteAsync(context, FunctionsErrors.BodyTooLarge, $"A call's body may hold {settings.MaxBodyBytes} bytes.").ConfigureAwait(false);
            return;
        }

        var (headers, headerProblem) = CallHeaders.Forwarded(request.Headers.Select(h => new KeyValuePair<string, IReadOnlyList<string>>(h.Key, [.. h.Value.Select(v => v ?? "")])),
            consumed, settings.MaxHeaderCount, settings.MaxHeaderBytes, validate: false, keepCookie: onDomain);
        if (headerProblem is not null)
        {
            await headerProblem.ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        var input = new CallInput(request.Method, path, request.QueryString.HasValue ? request.QueryString.Value![1..] : null, headers!, body, onDomain);
        var outcome = await calls.RunAsync(call!, project.OrganizationId, input, tenant.RequestId!.Value, tenant.ClientIp, context.RequestAborted).ConfigureAwait(false);
        switch (outcome)
        {
            case CallAnswer answer:
                await WriteAnswerAsync(context, directory, projectId, answer, onDomain).ConfigureAwait(false);
                break;
            case CallProblem failed:
                await WriteProblemAsync(context, writer, failed).ConfigureAwait(false);
                break;
            default:
                // The caller went away; there is nobody to answer.
                break;
        }
    }

    /// <summary>
    /// The caller from <c>Authorization: Bearer</c> (AC-3), or a guest. A token some check owns on this project is consumed: a
    /// refused one answers <c>401</c>, never a guest. Every other value is not read and reaches the function.
    /// </summary>
    private static async Task<(CallCaller? Caller, bool Consumed, Func<ProblemWriter, Task>? Refusal)> IdentifyAsync(HttpContext context, ProjectId projectId,
        TenantContextHolder tenant)
    {
        var services = context.RequestServices;
        if (context.Request.Headers.Authorization is not { Count: 1 } header || header[0] is not { } value
            || !value.StartsWith(Bearer, StringComparison.OrdinalIgnoreCase) || value.Length <= Bearer.Length)
        {
            return (CallCaller.Guest, false, null);
        }

        var token = value[Bearer.Length..];
        Func<ProblemWriter, Task> Refuse(ErrorDefinition error, string detail, bool challenge = false) =>
            writer => writer.WriteAsync(context, error, detail,
                headers: challenge ? new Dictionary<string, string> { ["WWW-Authenticate"] = "Bearer error=\"invalid_token\"" } : null);

        if (token.StartsWith("orl_", StringComparison.Ordinal))
        {
            return (null, true, Refuse(PlatformErrors.AuthForbidden, "A CLI login acts only on management operations; it cannot call a function."));
        }

        if (token.StartsWith("ora_", StringComparison.Ordinal))
        {
            return (null, true, Refuse(PlatformErrors.AuthForbidden, "An agent token calls a function through function.invoke, not /fn."));
        }

        if (token.StartsWith(FunctionKey.Prefix, StringComparison.Ordinal))
        {
            var outcome = services.GetRequiredService<FunctionKeyCheck>().Check(token);
            if (outcome.Key is not { } key)
            {
                return (null, true, Refuse(outcome.Error!, outcome.Detail!, challenge: true));
            }

            if (key.ProjectId != projectId)
            {
                return (null, true, Refuse(CredentialErrors.ProjectMismatch, "This function key belongs to another project."));
            }

            var credential = FunctionKeyCheck.Credential(key);
            tenant.Set(credential.Actor, credential.OrganizationId, credential.ProjectId);
            return (CallCaller.From(credential, token, key), true, null);
        }

        foreach (var check in services.GetServices<ICredentialCheck>())
        {
            if (!check.OwnsOn(token, projectId))
            {
                continue;
            }

            var result = await check.CheckAsync(token, projectId, tenant.ClientIp, context.RequestAborted).ConfigureAwait(false);
            if (result.Credential is not { } passed)
            {
                var error = Lookup(services, result.RefusalCode!);
                var headers = new Dictionary<string, string>();
                if (error.Status == 401)
                {
                    headers["WWW-Authenticate"] = "Bearer error=\"invalid_token\"";
                }

                if (result.RetryAfter is { } retry)
                {
                    headers[ApiHeaders.RetryAfter] = ((int)Math.Ceiling(retry.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                }

                return (null, true, writer => writer.WriteAsync(context, error, result.RefusalDetail!, headers: headers));
            }

            if (passed.Actor.Type == ActorType.ApiKey && !passed.Scopes.Contains(ApiScopes.FunctionsWrite, StringComparer.Ordinal))
            {
                return (null, true, Refuse(AccessErrors.ScopeRequired, $"Calling a function needs a key with the {ApiScopes.FunctionsWrite} scope."));
            }

            tenant.Set(passed.Actor, passed.OrganizationId, passed.ProjectId);
            return (CallCaller.From(passed, token, null), true, null);
        }

        if (token.StartsWith("ork_", StringComparison.Ordinal))
        {
            return (null, true, Refuse(CredentialErrors.TokenInvalid, "The token is not one Orvano issued.", challenge: true));
        }

        // Not ours: it reaches the function untouched, and the caller is a guest.
        return (CallCaller.Guest, false, null);
    }

    private static ErrorDefinition Lookup(IServiceProvider services, string code) =>
        services.GetRequiredService<ErrorCatalog>().All.FirstOrDefault(d => d.Code == code) ?? CredentialErrors.TokenInvalid;

    /// <summary>The path after the function name as sent, percent encoding kept; <c>/</c> when none.</summary>
    private static string PathAfter(HttpRequest request, string name)
    {
        var raw = RawPath(request);

        // /fn/{project}/{function} then the rest: skip three segments of the raw target.
        var at = 0;
        for (var i = 0; i < 3; i++)
        {
            at = at + 1 < raw.Length ? raw.IndexOf('/', at + 1) : -1;
            if (at < 0)
            {
                return "/";
            }
        }

        _ = name;
        return raw[at..];
    }

    /// <summary>The request's whole path as sent, percent encoding kept, with no query (spec 0083, AC-10, for a domain).</summary>
    internal static string RawPath(HttpRequest request)
    {
        var raw = request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()?.RawTarget;
        if (string.IsNullOrEmpty(raw))
        {
            // No raw target (an in memory server): the path as ASP.NET Core escapes it again.
            raw = (request.PathBase + request.Path).ToUriComponent();
        }
        else if (!raw.StartsWith('/'))
        {
            // Absolute form (a proxy style request line): keep only its path.
            var scheme = raw.IndexOf("://", StringComparison.Ordinal);
            var slash = scheme < 0 ? -1 : raw.IndexOf('/', scheme + 3);
            raw = slash < 0 ? "/" : raw[slash..];
        }

        var query = raw.IndexOf('?', StringComparison.Ordinal);
        if (query >= 0)
        {
            raw = raw[..query];
        }

        return raw.Length == 0 ? "/" : raw;
    }

    private static bool IsPlainPath(string path)
    {
        foreach (var c in path)
        {
            if (char.IsControl(c) || c is ' ' or '#' or '\\')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The body, at most <paramref name="max"/> bytes, or null when it holds more.</summary>
    private static async Task<byte[]?> ReadBodyAsync(HttpRequest request, int max, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream(request.ContentLength is { } length ? (int)length : 0);
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > max)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static async Task WriteAnswerAsync(HttpContext context, IProjectDirectory directory, ProjectId projectId, CallAnswer answer, bool onDomain)
    {
        var response = context.Response;
        response.StatusCode = answer.Status;
        foreach (var (name, value) in answer.Headers)
        {
            response.Headers[name] = CallAnswers.WireValues(name, value);
        }

        foreach (var (name, value) in onDomain ? CallAnswers.DomainFixed : CallAnswers.Fixed)
        {
            response.Headers[name] = value;
        }

        response.Headers[CallHeaders.Run] = answer.Run.ToString();
        if (!onDomain)
        {
            CallCors.AddToAnswer(context, directory, projectId);
        }
        if (answer.Body.Length > 0)
        {
            response.ContentLength = answer.Body.Length;
            await response.Body.WriteAsync(answer.Body, context.RequestAborted).ConfigureAwait(false);
        }
    }

    private static Task WriteProblemAsync(HttpContext context, ProblemWriter writer, CallProblem problem)
    {
        var headers = new Dictionary<string, string>();
        if (problem.Run is { } run)
        {
            headers[CallHeaders.Run] = run.ToString();
        }

        if (problem.RetryAfterSeconds is { } seconds)
        {
            headers[ApiHeaders.RetryAfter] = seconds.ToString(CultureInfo.InvariantCulture);
        }

        return writer.WriteAsync(context, problem.Error, problem.Detail, headers: headers);
    }
}
