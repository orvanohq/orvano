using System.Net.Sockets;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Projects.Resolution;

/// <summary>
/// What the Projects <c>Identify</c> stage found in <c>Orvano-Project</c>, kept on <c>HttpContext.Features</c> for its
/// <c>Authorize</c> stage (spec 0012, "Request pipeline").
/// </summary>
internal abstract record ProjectResolution
{
    private ProjectResolution()
    {
    }

    /// <summary>The header is missing or empty.</summary>
    public sealed record Missing : ProjectResolution;

    /// <summary>The header is not a project ID.</summary>
    public sealed record Malformed(IdParseError Error) : ProjectResolution;

    /// <summary>No project of the caller's organization has the ID, or there is no caller to ask for.</summary>
    public sealed record NotFound(ProjectId? ProjectId) : ProjectResolution;

    /// <summary>The project exists in the caller's organization, and the tenant context names it.</summary>
    public sealed record Found(ProjectId ProjectId) : ProjectResolution;

    /// <summary>The caller already names a project (a key), and the header names another one (spec 0013).</summary>
    public sealed record Mismatch(ProjectId ProjectId) : ProjectResolution;
}

/// <summary>
/// Stage 6, order 200, after Auth's (spec 0012): on an endpoint marked <c>RequiresProject</c>, reads
/// <c>Orvano-Project</c> and, for a caller with an organization, sets the tenant context's project; on an anonymous
/// endpoint with no caller it leaves an <see cref="AnonymousProject"/> instead (spec 0016). It refuses nothing
/// itself; <see cref="ProjectAuthorizeStage"/> does, after Auth's checks, so a caller with no session never learns
/// whether a project exists.
/// </summary>
internal sealed partial class ProjectIdentifyStage(RequestDelegate next, NpgsqlDataSource database, ILogger<ProjectIdentifyStage> logger)
{
    private const string Sql = "SELECT organization_id FROM projects.projects WHERE id = $1";

    public async Task InvokeAsync(HttpContext context, TenantContextHolder tenant)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<RequiresProjectMetadata>() is null)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var resolution = await ResolveAsync(context, tenant).ConfigureAwait(false);
        context.Features.Set(resolution);

        // Spec 0065, AC-1: only a resolved project gets the request's tenant log entry.
        if (resolution is ProjectResolution.Found found)
        {
            // Spec 0093, AC-5: and the request's span, metric and log scope.
            RequestTelemetry.SetProject(context, found.ProjectId);
        }

        await next(context).ConfigureAwait(false);
    }

    private async Task<ProjectResolution> ResolveAsync(HttpContext context, TenantContextHolder tenant)
    {
        var raw = context.Request.Headers[ApiHeaders.Project] is { Count: > 0 } values ? values[0] : null;
        if (string.IsNullOrEmpty(raw))
        {
            // Spec 0013: a caller that already names a project (a key) runs in it when the header is left out.
            return tenant.IsSet && tenant.ProjectId is { } own ? new ProjectResolution.Found(own) : new ProjectResolution.Missing();
        }

        if (!OrvanoId.TryParse<ProjectId>(raw, out var projectId, out var error))
        {
            return new ProjectResolution.Malformed(error);
        }

        // Spec 0016: an anonymous endpoint with no caller (the session refresh) reads the project by ID, in any
        // organization, and leaves it for the handler without setting a caller. Spec 0030: so does a guest on an
        // endpoint that allows guests.
        if (!tenant.IsSet && (context.GetEndpoint()?.Metadata.GetMetadata<IAllowAnonymous>() is not null
            || context.GetEndpoint()?.Metadata.GetMetadata<AllowsGuestsMetadata>() is not null))
        {
            var found = await ReadOwnerAsync(context, projectId).ConfigureAwait(false);
            if (found is not { } anyOrganization)
            {
                return new ProjectResolution.NotFound(projectId);
            }

            context.Features.Set(new AnonymousProject(projectId, OrganizationId.From(anyOrganization)));
            return new ProjectResolution.Found(projectId);
        }

        // No caller, or no organization: read nothing. Auth's Authorize answers 401 or 403 before ours runs.
        if (!tenant.IsSet || tenant.OrganizationId is not { } organizationId)
        {
            return new ProjectResolution.NotFound(projectId);
        }

        // A caller that already names a project (a key, or the test stage) keeps it; another project is a mismatch.
        if (tenant.ProjectId is { } already)
        {
            return already == projectId ? new ProjectResolution.Found(projectId) : new ProjectResolution.Mismatch(projectId);
        }

        var owner = await ReadOwnerAsync(context, projectId).ConfigureAwait(false);
        if (owner != organizationId.Value)
        {
            return new ProjectResolution.NotFound(projectId);
        }

        tenant.SetProject(projectId);
        return new ProjectResolution.Found(projectId);
    }

    /// <summary>The project's organization, or <see langword="null"/> when no project has the ID.</summary>
    private async Task<Guid?> ReadOwnerAsync(HttpContext context, ProjectId projectId)
    {
        try
        {
            await using var command = database.CreateCommand(Sql);
            command.Parameters.Add(new NpgsqlParameter { Value = projectId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            return await command.ExecuteScalarAsync(context.RequestAborted).ConfigureAwait(false) as Guid?;
        }
        catch (Exception exception) when (exception is NpgsqlException or SocketException or TimeoutException or DatabaseNotReadyException)
        {
            var level = DatabaseFailures.LevelOf(exception);
            LogLookupFailed(logger, level, exception);
            throw new ApiException(PlatformErrors.ServiceUnavailable, "The project could not be checked.",
                headers: new Dictionary<string, string> { [ApiHeaders.RetryAfter] = "5" });
        }
    }

    [LoggerMessage(Message = "A project could not be checked; answering service.unavailable")]
    private static partial void LogLookupFailed(ILogger logger, LogLevel level, Exception exception);
}

/// <summary>
/// Stage 8, order 200, after Auth's (spec 0012): on an endpoint marked <c>RequiresProject</c>, refuses a missing
/// (<c>project.required</c>), malformed (<c>id.invalid</c>, <c>id.wrong_type</c>) or unknown
/// (<c>project.not_found</c>) project, and a header that names another project than the caller's own
/// (<c>project.mismatch</c>, spec 0013).
/// </summary>
internal sealed class ProjectAuthorizeStage(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<RequiresProjectMetadata>() is null)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var writer = ProblemWriter.For(context);
        switch (context.Features.Get<ProjectResolution>())
        {
            case ProjectResolution.Found:
                await next(context).ConfigureAwait(false);
                return;
            case ProjectResolution.Missing or null:
                await writer.WriteAsync(context, ProjectsErrors.ProjectRequired, $"This call acts in a project, and the request has no {ApiHeaders.Project} header.").ConfigureAwait(false);
                return;
            case ProjectResolution.Malformed malformed:
                await writer.WriteAsync(context, IdProblems.For(malformed.Error.Expected, ApiHeaders.Project, malformed.Error)).ConfigureAwait(false);
                return;
            case ProjectResolution.Mismatch:
                await writer.WriteAsync(context, ProjectsErrors.ProjectMismatch,
                    $"This credential belongs to another project than the one in the {ApiHeaders.Project} header.").ConfigureAwait(false);
                return;
            case ProjectResolution.NotFound notFound:
                await writer.WriteAsync(context, ProjectsErrors.ProjectNotFound,
                    $"No project of your organization has the ID {notFound.ProjectId} (from the {ApiHeaders.Project} header).").ConfigureAwait(false);
                return;
        }
    }
}
