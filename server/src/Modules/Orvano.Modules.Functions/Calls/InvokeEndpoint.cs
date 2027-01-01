using System.ComponentModel.DataAnnotations;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Permissions;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Functions.CallKeys;
using Orvano.Wire;
using Orvano.Wire.Api;

namespace Orvano.Modules.Functions.Calls;

/// <summary>A direct call of a function (spec 0062, AC-9): the request the function receives.</summary>
internal sealed class FunctionCallRequest
{
    /// <summary>The HTTP method, uppercase letters. Default <c>POST</c>.</summary>
    [RegularExpression("^[A-Z]{1,16}$")]
    public string? Method { get; init; }

    /// <summary>The path after the function name, starting <c>/</c>, at most 1,024 bytes. Default <c>/</c>.</summary>
    public string? Path { get; init; }

    /// <summary>The query without its <c>?</c>, at most 8,192 bytes.</summary>
    public string? Query { get; init; }

    /// <summary>Request headers by name. Names are HTTP tokens; Orvano's own and hop by hop headers are removed as on <c>/fn</c>.</summary>
    public FunctionHeaders? Headers { get; init; }

    /// <summary>The body as text, or as base64 when <c>body_encoding</c> is <c>base64</c>.</summary>
    public string? Body { get; init; }

    /// <summary>How <c>body</c> is written: <c>utf8</c> (default) or <c>base64</c>.</summary>
    public FunctionBodyEncoding? BodyEncoding { get; init; }
}

/// <summary><c>POST /v1/functions/{function}/invoke</c> (<c>function.invoke</c>), the same call path as <c>/fn</c> with trigger <c>call</c>.</summary>
internal static class InvokeEndpoint
{
    private const string InvokeTool = """
        Call one of the project's functions and read its answer. method (default POST), path (default /), query, headers (an object of strings) and body (text, or base64 with body_encoding base64) build the request the function receives. The answer holds the function's status, its headers, its body (body_encoding utf8 or base64), duration_ms, cold_start and run_id; read the run's logs with get_function_logs. A function closed to this token answers function.not_found. Calling a function runs its code, which may change data: treat it like any change.
        """;

    private const string TestSummary =
        "Call a function as a member, past its invoke rule, and answer what it answered, as function.invoke does. The CLI's functions invoke and the console's test call use it; the function sees caller account.";

    /// <summary>
    /// Maps <c>function.test_invoke</c>, the <c>management</c> twin of <c>function.invoke</c> on the same handler (spec 0062,
    /// build note): a CLI login and the console reach only <c>management</c>, and a member who may deploy code may run it.
    /// </summary>
    public static void MapTwin(RouteGroupBuilder functions, long maxJsonBody)
    {
        functions.MapPost("/{function}/test_invoke", InvokeAsync)
            .RequiresRole(ApiRole.Developer)
            .IgnoresIdempotencyKey()
            .WithJsonBodyLimit(maxJsonBody, FunctionsErrors.BodyTooLarge)
            .AdmitsBody(AdmitAsync)
            .WithName("function.test_invoke")
            .WithSummary(TestSummary)
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, FunctionsErrors.CallInvalid,
                FunctionsErrors.UriTooLong, FunctionsErrors.BodyTooLarge, FunctionsErrors.HeadersTooLarge, FunctionsErrors.DepthExceeded, FunctionsErrors.NotDeployed,
                FunctionsErrors.CallBusy, FunctionsErrors.CallUnavailable, FunctionsErrors.Rebuilding, FunctionsErrors.SecretsUnavailable, FunctionsErrors.CallFailed, FunctionsErrors.CallTimeout,
                FunctionsErrors.CallOutOfMemory, FunctionsErrors.CallCrashed, FunctionsErrors.CallStartFailed, FunctionsErrors.ResponseTooLarge, FunctionsErrors.BadAnswer,
                AccessErrors.CsrfFailed);
    }

    public static void Map(RouteGroupBuilder functions, long maxJsonBody)
    {
        functions.MapPost("/{function}/invoke", InvokeAsync)
            .AllowsGuests()
            .RequiresScope(ApiScopes.FunctionsWrite)
            .IgnoresIdempotencyKey()
            .WithJsonBodyLimit(maxJsonBody, FunctionsErrors.BodyTooLarge)
            .AdmitsBody(AdmitAsync)
            .WithName("function.invoke")
            .WithSummary("Call a function and answer what it answered: its status, headers and body, with the run ID. The function's invoke rule decides who may call it; server keys with functions.write always may.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, FunctionsErrors.CallInvalid,
                FunctionsErrors.UriTooLong, FunctionsErrors.BodyTooLarge, FunctionsErrors.HeadersTooLarge, FunctionsErrors.DepthExceeded, FunctionsErrors.NotDeployed,
                FunctionsErrors.CallBusy, FunctionsErrors.CallUnavailable, FunctionsErrors.Rebuilding, FunctionsErrors.SecretsUnavailable, FunctionsErrors.CallFailed, FunctionsErrors.CallTimeout,
                FunctionsErrors.CallOutOfMemory, FunctionsErrors.CallCrashed, FunctionsErrors.CallStartFailed, FunctionsErrors.ResponseTooLarge, FunctionsErrors.BadAnswer)
            .McpTool("invoke_function", "Call a function", InvokeTool, destructive: true);
    }

    private static async Task<Results<Ok<FunctionCallResult>, ProblemResult>> InvokeAsync(
        [FromRoute(Name = "function")] string name,
        FunctionCallRequest request,
        HttpContext http,
        ITenantContext tenant,
        TenantContextHolder holder,
        ICallerDatabase callerDatabase,
        IProjectDirectory directory,
        IDryRunContext dryRun,
        FunctionCalls calls,
        IOptions<FunctionsOptions> options,
        CancellationToken cancellationToken)
    {
        var settings = options.Value.Calls;
        var method = request.Method ?? "POST";
        var path = request.Path ?? "/";
        if (Encoding.UTF8.GetByteCount(path) > CallOptions.MaxPathBytes || (request.Query is { } q && Encoding.UTF8.GetByteCount(q) > CallOptions.MaxQueryBytes))
        {
            return FunctionsErrors.UriTooLong.Problem("path may hold 1,024 bytes and query 8,192.");
        }

        if (path.Length == 0 || path[0] != '/' || path.Any(c => char.IsControl(c) || c is ' ' or '#' or '\\')
            || (request.Query is { } query && query.Any(c => char.IsControl(c) || c is ' ' or '#')))
        {
            return FunctionsErrors.CallInvalid.Problem("path starts with / and, like query, holds no control character, space or #; path holds no backslash.");
        }

        byte[] body;
        if (request.BodyEncoding == FunctionBodyEncoding.Base64)
        {
            var buffer = new byte[((request.Body?.Length ?? 0) * 3 / 4) + 3];
            if (!Convert.TryFromBase64String(request.Body ?? "", buffer, out var written))
            {
                return FunctionsErrors.CallInvalid.Problem("body does not decode as base64.");
            }

            body = buffer[..written];
        }
        else
        {
            body = Encoding.UTF8.GetBytes(request.Body ?? "");
        }

        if (body.Length > settings.MaxBodyBytes)
        {
            return FunctionsErrors.BodyTooLarge.Problem($"A call's body may hold {settings.MaxBodyBytes} bytes.");
        }

        var sent = (request.Headers?.Values ?? new Dictionary<string, string>()).Select(h => new KeyValuePair<string, IReadOnlyList<string>>(h.Key, [h.Value ?? ""])).ToList();
        if (http.Request.Headers["Idempotency-Key"] is { Count: 1 } idempotency && !sent.Any(h => h.Key.Equals("Idempotency-Key", StringComparison.OrdinalIgnoreCase)))
        {
            // Accepted and not stored (AC-9): the function gets it, to deduplicate.
            sent.Add(new("Idempotency-Key", [idempotency.ToString()]));
        }

        var (headers, headerProblem) = CallHeaders.Forwarded(sent, consumedAuthorization: false, settings.MaxHeaderCount, settings.MaxHeaderBytes, validate: true);
        if (headerProblem is not null)
        {
            return headerProblem;
        }

        var projectId = callerDatabase.Project;
        var call = http.Features.Get<PreparedCall>()
            ?? throw new InvalidOperationException("A direct call reached its endpoint without AdmitAsync.");
        if (dryRun.Active)
        {
            // Checked the caller, the rule, the deployment, the caps and the depth; called nothing (AC-9).
            return TypedResults.Ok(new FunctionCallResult(null, null, null, null, FunctionBodyEncoding.Utf8, 0, false));
        }

        var organization = tenant.OrganizationId ?? (await directory.FindAsync(projectId, cancellationToken).ConfigureAwait(false))?.OrganizationId;
        if (organization is null)
        {
            return ToProblem(FunctionCalls.NotFound(name));
        }

        var outcome = await calls.RunAsync(call, organization.Value, new CallInput(method, path, request.Query, headers!, body), holder.RequestId!.Value,
            holder.ClientIp, cancellationToken).ConfigureAwait(false);
        switch (outcome)
        {
            case CallAnswer answer:
                var text = Utf8OrNull(answer.Body);
                http.Response.Headers[CallHeaders.Run] = answer.Run.ToString();
                return TypedResults.Ok(new FunctionCallResult(answer.Run, answer.Status, new FunctionHeaders(answer.Headers), text ?? Convert.ToBase64String(answer.Body),
                    text is null ? FunctionBodyEncoding.Base64 : FunctionBodyEncoding.Utf8, answer.DurationMs, answer.ColdStart));
            case CallProblem failed:
                return ToProblem(failed);
            default:
                throw new OperationCanceledException(cancellationToken);
        }
    }

    /// <summary>
    /// Runs before stage 9 reads the body (AC-9), as <c>/fn</c> does: the function, its rule, its deployment and the depth first,
    /// so a caller who may not call leaves no body here, then the body from the in flight budget within its time. The budget
    /// counts the JSON as sent, which is never smaller than the body inside it.
    /// </summary>
    private static async Task<BodyAdmission> AdmitAsync(HttpContext http)
    {
        var services = http.RequestServices;
        var callerDatabase = services.GetRequiredService<ICallerDatabase>();
        var projectId = callerDatabase.Project;
        var caller = CallerOf(services.GetRequiredService<TenantContextHolder>(), callerDatabase.Caller, http);
        var (call, problem) = await services.GetRequiredService<FunctionCalls>()
            .PrepareAsync(projectId, http.Request.RouteValues["function"] as string ?? "", caller, CallTrigger.Call, http.RequestAborted).ConfigureAwait(false);
        if (problem is not null)
        {
            return BodyAdmission.Refuse(ToProblem(problem));
        }

        http.Features.Set(call);
        return BodyAdmission.Admit(services.GetRequiredService<CallBudget>().Open(projectId),
            services.GetRequiredService<IOptions<FunctionsOptions>>().Value.Calls.BodyTimeout, ToProblem(CallBudget.Busy));
    }

    /// <summary>
    /// The caller of a <c>/v1</c> request: its permission caller as <c>ICallerDatabase</c> decides it (AC-9). A member on the
    /// <c>management</c> twin is a bypass caller of type <c>account</c>.
    /// </summary>
    private static CallCaller CallerOf(TenantContextHolder tenant, PermissionCaller permission, HttpContext http)
    {
        if (!tenant.IsSet)
        {
            return CallCaller.Guest;
        }

        var actor = tenant.Actor;
        var key = http.Features.Get<FunctionKeyCaller>()?.Key;
        var token = actor.Type == ActorType.User ? BearerToken(http.Request) : null;

        // An agent without admin is matched as a guest.
        var matched = actor.Type == ActorType.Agent && !permission.Bypass ? PermissionCaller.Guest : permission;
        return new CallCaller(actor.Type.ToName(), actor.Id, matched, permission.UserId, permission.Labels, token, key);
    }

    private static string? BearerToken(HttpRequest request)
    {
        const string Bearer = "Bearer ";
        return request.Headers.Authorization is { Count: 1 } values && values[0] is { } value && value.StartsWith(Bearer, StringComparison.OrdinalIgnoreCase)
            ? value[Bearer.Length..]
            : null;
    }

    private static string? Utf8OrNull(byte[] body)
    {
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(body);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static ProblemResult ToProblem(CallProblem problem)
    {
        var result = problem.Error.Problem(problem.Detail);
        if (problem.Run is { } run)
        {
            result = result.WithHeader(CallHeaders.Run, run.ToString());
        }

        if (problem.RetryAfterSeconds is { } seconds)
        {
            result = result.WithHeader(ApiHeaders.RetryAfter, seconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return result;
    }
}
