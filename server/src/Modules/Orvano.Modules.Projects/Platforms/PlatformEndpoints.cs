using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Core;
using Orvano.Modules.Projects.Cors;
using Orvano.Modules.Projects.Domain;
using Orvano.Modules.Projects.Persistence;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Projects.Platforms;

/// <summary>A platform to register on the project in <c>Orvano-Project</c>.</summary>
internal sealed class CreatePlatformRequest
{
    /// <summary><c>web</c>, <c>ios</c> or <c>android</c>. It never changes.</summary>
    [Required]
    public required string Type { get; init; }

    /// <summary>A name for people: 1 to 63 characters after trimming, no control characters.</summary>
    [Required(AllowEmptyStrings = true)]
    public required string Name { get; init; }

    /// <summary>The web origin, iOS bundle id or Android package name, by the rule of its type.</summary>
    [Required(AllowEmptyStrings = true)]
    public required string Identifier { get; init; }
}

/// <summary>A client app allowed to call a project.</summary>
/// <param name="Id">The platform.</param>
/// <param name="ProjectId">The project it belongs to.</param>
/// <param name="Type"><c>web</c>, <c>ios</c> or <c>android</c>.</param>
/// <param name="Name">Its name.</param>
/// <param name="Identifier">The web origin, bundle id or package name, in its normal form.</param>
/// <param name="CreatedAt">When it was registered.</param>
/// <param name="UpdatedAt">When it last changed.</param>
internal sealed record PlatformBody(PlatformId Id, ProjectId ProjectId, string Type, string Name, string Identifier, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static PlatformBody From(Platform platform) =>
        new(platform.Id, platform.ProjectId, platform.Type.ToName(), platform.Name, platform.Identifier, platform.CreatedAt, platform.UpdatedAt);
}

/// <summary>
/// The platform endpoints (spec 0012, "API surface"): <c>/v1/platforms</c>, each acting in the project the
/// <c>Orvano-Project</c> header names. Every read and write runs in a <see cref="ProjectsDbContext"/> transaction, so
/// the project wall shows the project's own platforms only.
/// </summary>
internal static partial class PlatformEndpoints
{
    public static void Map(RouteGroupBuilder platforms)
    {
        platforms.MapPost("", CreateAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("platform.create")
            .WithSummary("Register a platform on the project: a web origin, an iOS bundle id or an Android package name.")
            .WithErrors(ProjectsErrors.ProjectRequired, ProjectsErrors.ProjectNotFound, ProjectsErrors.PlatformIdentifierTaken, ProjectsErrors.PlatformLimitReached, AccessErrors.CsrfFailed);

        platforms.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("platform.list")
            .WithSummary("List the project's platforms, oldest first.")
            .WithErrors(ProjectsErrors.ProjectRequired, ProjectsErrors.ProjectNotFound);
    }

    private static async Task<Results<Created<PlatformBody>, ProblemResult>> CreateAsync(
        CreatePlatformRequest request,
        ProjectsDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IDryRunContext dryRun,
        IOptions<ProjectsOptions> options,
        WebOriginSnapshot origins,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var errors = new List<FieldError>();
        if (!PlatformTypes.TryFromName(request.Type, out var type))
        {
            errors.Add(new FieldError("body", "type", "invalid", "A platform type is web, ios or android."));
        }

        if (!DisplayName.TryCheck(request.Name, "platform", out var name, out var nameCode, out var nameReason))
        {
            errors.Add(new FieldError("body", "name", nameCode, nameReason));
        }

        string? identifier = null;
        if (errors.All(e => e.Field != "type") && !PlatformIdentifier.TryCreate(type, request.Identifier, out identifier, out var identifierReason))
        {
            errors.Add(new FieldError("body", "identifier", "invalid_format", identifierReason));
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        var projectId = ProjectOf(tenant);
        var now = time.GetUtcNow();
        var platform = Platform.Create(projectId, type, name, identifier!, now);
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            // Two creates take turns here, and a create waits for, or loses to, a delete of the project.
            var held = await db.Database.SqlQuery<int>($"SELECT 1 AS \"Value\" FROM projects.projects WHERE id = {projectId.Value} FOR NO KEY UPDATE")
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            if (held.Count == 0)
            {
                return ProjectsErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");
            }

            var limit = options.Value.MaxPlatformsPerProject;
            if (await db.Platforms.CountAsync(cancellationToken).ConfigureAwait(false) >= limit)
            {
                return ProjectsErrors.PlatformLimitReached.Problem($"The project already holds {limit} platforms, the most this instance allows.");
            }

            db.Platforms.Add(platform);
            try
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DbUpdateException exception) when (IsIdentifierTaken(exception))
            {
                return IdentifierTaken(type, platform.Identifier);
            }

            var (connection, raw) = Raw(db, transaction);
            await outbox.WriteAsync(connection, raw, PlatformCreated.Definition, tenant.OrganizationId, projectId, null,
                new PlatformCreated(platform.Id, projectId, type.ToName(), platform.Name, platform.Identifier), now, cancellationToken).ConfigureAwait(false);
            await audit.WriteAsync(connection, raw, new AuditEntry(PlatformCreated.EventType, "platform", platform.Id.ToString(),
                AuditDiff.Of(null, Fields(platform)), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!dryRun.Active)
        {
            await origins.RefreshAfterChangeAsync(cancellationToken).ConfigureAwait(false);
        }

        return ApiResults.Created($"/v1/platforms/{platform.Id}", PlatformBody.From(platform));
    }

    private static async Task<Ok<Page<PlatformBody>>> ListAsync(PageRequest page, ProjectsDbContext db, CancellationToken cancellationToken)
    {
        Guid? after = null;
        if (page.AfterKeys(1) is { } keys)
        {
            if (keys[0].ValueKind != System.Text.Json.JsonValueKind.String || !PlatformId.TryParse(keys[0].GetString(), null, out var id))
            {
                throw PageRequest.InvalidCursor();
            }

            after = id.Value;
        }

        List<Platform> rows;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            rows = await db.Platforms
                .FromSql($"SELECT * FROM projects.platforms WHERE ({after}::uuid IS NULL OR id > {after}::uuid) ORDER BY id LIMIT {page.Limit + 1}")
                .AsNoTracking()
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return TypedResults.Ok(page.ToPage([.. rows.Select(PlatformBody.From)], p => [p.Id.ToString()]));
    }

    /// <summary>The project the tenant context names: set by the Projects <c>Identify</c> stage before any marked endpoint runs.</summary>
    public static ProjectId ProjectOf(ITenantContext tenant) =>
        tenant.ProjectId ?? throw new InvalidOperationException("A platform endpoint ran with no project in the tenant context.");

    public static (NpgsqlConnection Connection, NpgsqlTransaction Transaction) Raw(ProjectsDbContext db, IDbContextTransaction transaction) =>
        ((NpgsqlConnection)db.Database.GetDbConnection(), (NpgsqlTransaction)transaction.GetDbTransaction());

    public static IReadOnlyList<(string Name, object Value)> Fields(Platform platform) =>
        [("type", platform.Type.ToName()), ("name", platform.Name), ("identifier", platform.Identifier)];

    public static bool IsIdentifierTaken(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: ProjectsDbContext.PlatformIdentifierIndex };

    public static ProblemResult IdentifierTaken(PlatformType type, string identifier) =>
        ProjectsErrors.PlatformIdentifierTaken.Problem($"The project already has a {type.ToName()} platform with the identifier {identifier}.");
}
