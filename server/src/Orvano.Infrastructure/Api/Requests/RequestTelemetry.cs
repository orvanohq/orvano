using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Api.Requests;

/// <summary>The <c>Telemetry:Metrics:ProjectLabel</c> setting (spec 0093, AC-7).</summary>
public sealed class RequestTelemetryOptions
{
    /// <summary>The configuration section.</summary>
    public const string Section = "Telemetry:Metrics";

    /// <summary>Whether <c>http.server.request.duration</c> carries <c>orvano.project_id</c>. Default on.</summary>
    public bool ProjectLabel { get; set; } = true;
}

/// <summary>
/// Puts a request's project and operation on its telemetry (spec 0093, AC-5 and AC-6). The one place a request's
/// project is set: the tenant log entry's <see cref="TenantLogProject"/>, the span, the request metric and the log scope
/// all take it from here (<c>TenantLogProjectAllowListTests</c>).
/// </summary>
public static class RequestTelemetry
{
    /// <summary>The span and metric tag of the project.</summary>
    public const string ProjectTag = "orvano.project_id";

    /// <summary>The span tag of the matched endpoint's name.</summary>
    public const string OperationTag = "orvano.operation";

    /// <summary>
    /// Records <paramref name="projectId"/> as the request's project. Each step skips quietly when its target is missing:
    /// no span (no listener), no metrics feature (a request the MCP server runs in process, an in memory test server).
    /// </summary>
    /// <param name="context">The request.</param>
    /// <param name="projectId">The project the request was resolved to.</param>
    /// <param name="guest">Whether the request was served as a guest without the tenant context (<c>/fn</c>).</param>
    public static void SetProject(HttpContext context, ProjectId projectId, bool guest = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Features.Set(new TenantLogProject(projectId, guest));

        var text = projectId.ToString();
        Activity.Current?.SetTag(ProjectTag, text);

        var label = context.RequestServices.GetService<IOptions<RequestTelemetryOptions>>()?.Value.ProjectLabel ?? true;
        if (label && context.Features.Get<IHttpMetricsTagsFeature>() is { } metrics && !metrics.Tags.Any(tag => tag.Key == ProjectTag))
        {
            metrics.Tags.Add(new(ProjectTag, text));
        }

        if (context.Features.Get<RequestLogScope>() is { } scope)
        {
            scope.ProjectId = text;
        }
    }

    /// <summary>Tags the current span with the name of the endpoint the request matched, when it has one.</summary>
    internal static void SetOperation(string? operation)
    {
        if (operation is not null)
        {
            Activity.Current?.SetTag(OperationTag, operation);
        }
    }
}
