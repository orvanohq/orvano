using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Modules.Projects.Domain;
using Orvano.Modules.Projects.Provisioning;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Projects.Projects;

/// <summary>A project to make.</summary>
internal sealed class CreateProjectRequest
{
    /// <summary>The project's name: 1 to 63 characters after trimming, no control characters, unique in the organization ignoring case.</summary>
    [Required(AllowEmptyStrings = true)]
    public required string Name { get; init; }
}

/// <summary>A project: one app's backend, with its own database schema.</summary>
/// <param name="Id">The project.</param>
/// <param name="OrganizationId">The organization it belongs to.</param>
/// <param name="Name">Its name.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="UpdatedAt">When its name last changed.</param>
internal sealed record ProjectBody(ProjectId Id, OrganizationId OrganizationId, string Name, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static ProjectBody From(Project project) =>
        new(project.Id, project.OrganizationId, project.Name.Value, project.CreatedAt, project.UpdatedAt);
}

/// <summary>
/// The project endpoints (spec 0012, "API surface"): <c>/v1/projects</c>. They name the project in the path, act in
/// the caller's organization, and take no <c>Orvano-Project</c> header.
/// </summary>
internal static partial class ProjectEndpoints
{
    private const string Columns = "id, organization_id, name, created_at, updated_at";

    private const string ListSql = $"""
        SELECT {Columns} FROM projects.projects
        WHERE organization_id = $1 AND ($2::uuid IS NULL OR id < $2)
        ORDER BY id DESC
        LIMIT $3
        """;

    private const string GetSql = $"SELECT {Columns} FROM projects.projects WHERE id = $1 AND organization_id = $2";

    public static void Map(RouteGroupBuilder projects)
    {
        projects.MapPost("", CreateAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("project.create")
            .WithSummary("Create a project: its own database schema, roles and, a moment later, its signing key.")
            .WithErrors(ProjectsErrors.ProjectNameTaken, AccessErrors.CsrfFailed);

        projects.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("project.list")
            .WithSummary("List the organization's projects, newest first.");

        projects.MapGet("/{project_id}", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("project.get")
            .WithSummary("Get one project.")
            .WithErrors(ProjectsErrors.ProjectNotFound);
    }

    private static async Task<Results<Created<ProjectBody>, ProblemResult>> CreateAsync(
        CreateProjectRequest request,
        ProjectProvisioner provisioner,
        ITenantContext tenant,
        IDryRunContext dryRun,
        ProjectsMetrics metrics,
        CancellationToken cancellationToken)
    {
        var organizationId = OrganizationOf(tenant);
        var result = await provisioner.CreateAsync(organizationId, request.Name, cancellationToken).ConfigureAwait(false);
        switch (result)
        {
            case CreateProjectResult.Created created:
                if (!dryRun.Active)
                {
                    metrics.Created();
                }

                return ApiResults.Created($"/v1/projects/{created.ProjectId}", ProjectBody.From(created.Project));
            case CreateProjectResult.InvalidName invalid:
                return PlatformErrors.ValidationFailed.Problem([new FieldError("body", "name", invalid.Code, invalid.Reason)]);
            case CreateProjectResult.NameTaken:
                return ProjectsErrors.ProjectNameTaken.Problem($"A project of the organization is already named '{request.Name.Trim()}'.");
            default:
                // A member always has an organization, so this is a server fault, never the caller's.
                throw new InvalidOperationException("The caller's organization does not exist.");
        }
    }

    private static async Task<Ok<Page<ProjectBody>>> ListAsync(PageRequest page, NpgsqlDataSource database, ITenantContext tenant, CancellationToken cancellationToken)
    {
        Guid? after = null;
        if (page.AfterKeys(1) is { } keys)
        {
            if (keys[0].ValueKind != JsonValueKind.String || !ProjectId.TryParse(keys[0].GetString(), null, out var id))
            {
                throw PageRequest.InvalidCursor();
            }

            after = id.Value;
        }

        var rows = new List<ProjectBody>();
        await using (var command = database.CreateCommand(ListSql))
        {
            command.Parameters.Add(Uuid(OrganizationOf(tenant).Value));
            command.Parameters.Add(new NpgsqlParameter { Value = (object?)after ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            command.Parameters.Add(new NpgsqlParameter { Value = page.Limit + 1, NpgsqlDbType = NpgsqlDbType.Integer });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(Read(reader));
            }
        }

        return TypedResults.Ok(page.ToPage(rows, p => [p.Id.ToString()]));
    }

    private static async Task<Results<Ok<ProjectBody>, ProblemResult>> GetAsync(
        [FromRoute(Name = "project_id")] ProjectId projectId,
        NpgsqlDataSource database,
        ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(GetSql);
        command.Parameters.Add(Uuid(projectId.Value));
        command.Parameters.Add(Uuid(OrganizationOf(tenant).Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? TypedResults.Ok(Read(reader))
            : NotFound(projectId);
    }

    /// <summary>The <c>project.not_found</c> problem for <paramref name="projectId"/>.</summary>
    public static ProblemResult NotFound(ProjectId projectId) =>
        ProjectsErrors.ProjectNotFound.Problem($"No project of your organization has the ID {projectId}.");

    /// <summary>The caller's organization. A role marked endpoint only runs for a member, who always has one.</summary>
    public static OrganizationId OrganizationOf(ITenantContext tenant) =>
        tenant.OrganizationId ?? throw new InvalidOperationException("A project endpoint ran for a caller with no organization.");

    private static ProjectBody Read(NpgsqlDataReader reader) =>
        new(ProjectId.From(reader.GetGuid(0)), OrganizationId.From(reader.GetGuid(1)), reader.GetString(2),
            reader.GetFieldValue<DateTimeOffset>(3), reader.GetFieldValue<DateTimeOffset>(4));

    private static NpgsqlParameter Uuid(Guid value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Uuid };
}
