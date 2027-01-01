using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Audit;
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

/// <summary>A change to a platform. Its type never changes.</summary>
internal sealed class UpdatePlatformRequest
{
    /// <summary>A new name: 1 to 63 characters after trimming, no control characters.</summary>
    public Optional<string?> Name { get; init; }

    /// <summary>A new identifier, by the rule of the platform's type.</summary>
    public Optional<string?> Identifier { get; init; }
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

        platforms.MapGet("/{platform_id}", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("platform.get")
            .WithSummary("Get one of the project's platforms.")
            .WithErrors(ProjectsErrors.ProjectRequired, ProjectsErrors.ProjectNotFound, ProjectsErrors.PlatformNotFound);

        platforms.MapPatch("/{platform_id}", UpdateAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("platform.update")
            .WithSummary("Change a platform's name or identifier. Its type never changes.")
            .WithErrors(ProjectsErrors.ProjectRequired, ProjectsErrors.ProjectNotFound, ProjectsErrors.PlatformNotFound, ProjectsErrors.PlatformIdentifierTaken, AccessErrors.CsrfFailed);

        platforms.MapDelete("/{platform_id}", DeleteAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("platform.delete")
            .WithSummary("Remove a platform: its pages and apps can no longer read the project's answers from a browser.")
            .WithErrors(ProjectsErrors.ProjectRequired, ProjectsErrors.ProjectNotFound, ProjectsErrors.PlatformNotFound, AccessErrors.CsrfFailed);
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

    private static async Task<Results<Ok<PlatformBody>, ProblemResult>> GetAsync(
        [FromRoute(Name = "platform_id")] PlatformId platformId,
        ProjectsDbContext db,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var platform = await db.Platforms.AsNoTracking().FirstOrDefaultAsync(p => p.Id == platformId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return platform is null ? NotFound(platformId) : TypedResults.Ok(PlatformBody.From(platform));
    }

    private static async Task<Results<Ok<PlatformBody>, ProblemResult>> UpdateAsync(
        [FromRoute(Name = "platform_id")] PlatformId platformId,
        UpdatePlatformRequest request,
        ProjectsDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        IDryRunContext dryRun,
        WebOriginSnapshot origins,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var errors = new List<FieldError>();
        string? name = null;
        if (request.Name.HasValue)
        {
            if (request.Name.Value is null)
            {
                errors.Add(new FieldError("body", "name", "required", "A platform needs a name; leave the field out to keep it."));
            }
            else if (!DisplayName.TryCheck(request.Name.Value, "platform", out var trimmed, out var code, out var reason))
            {
                errors.Add(new FieldError("body", "name", code, reason));
            }
            else
            {
                name = trimmed;
            }
        }

        if (request.Identifier.HasValue && request.Identifier.Value is null)
        {
            errors.Add(new FieldError("body", "identifier", "required", "A platform needs an identifier; leave the field out to keep it."));
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        var projectId = ProjectOf(tenant);
        var now = time.GetUtcNow();
        Platform platform;
        IReadOnlyList<(string Name, object? Value)> before;
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var found = await LockAsync(db, platformId, cancellationToken).ConfigureAwait(false);
            if (found is null)
            {
                return NotFound(platformId);
            }

            platform = found;
            string? identifier = null;
            if (request.Identifier.HasValue && !PlatformIdentifier.TryCreate(platform.Type, request.Identifier.Value, out identifier, out var identifierReason))
            {
                return PlatformErrors.ValidationFailed.Problem([new FieldError("body", "identifier", "invalid_format", identifierReason)]);
            }

            var old = Fields(platform).ToDictionary(f => f.Name, f => f.Value);
            var changed = platform.Change(name, identifier, now);
            var (connection, raw) = Raw(db, transaction);
            if (changed.Count == 0)
            {
                // Nothing to change: nothing to write, and a retry with the same key answers the same.
                await idempotency.MarkCommittedAsync(connection, raw, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return TypedResults.Ok(PlatformBody.From(platform));
            }

            before = [.. changed.Select(field => (field, old[field]))];
            var after = Fields(platform).Where(f => changed.Contains(f.Name)).ToList();
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await outbox.WriteAsync(connection, raw, PlatformUpdated.Definition, tenant.OrganizationId, projectId, null,
                new PlatformUpdated(platform.Id, projectId, platform.Type.ToName(), platform.Name, platform.Identifier), now, cancellationToken).ConfigureAwait(false);
            await audit.WriteAsync(connection, raw, new AuditEntry(PlatformUpdated.EventType, "platform", platform.Id.ToString(),
                AuditDiff.Of(before, after), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            return NotFound(platformId);
        }
        catch (DbUpdateException exception) when (IsIdentifierTaken(exception))
        {
            return ProjectsErrors.PlatformIdentifierTaken.Problem("The project already has a platform of this type with this identifier.");
        }

        if (!dryRun.Active)
        {
            await origins.RefreshAfterChangeAsync(cancellationToken).ConfigureAwait(false);
        }

        return TypedResults.Ok(PlatformBody.From(platform));
    }

    private static async Task<Results<NoContent, ProblemResult>> DeleteAsync(
        [FromRoute(Name = "platform_id")] PlatformId platformId,
        ProjectsDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IDryRunContext dryRun,
        WebOriginSnapshot origins,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var projectId = ProjectOf(tenant);
        var now = time.GetUtcNow();
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var platform = await LockAsync(db, platformId, cancellationToken).ConfigureAwait(false);
            if (platform is null)
            {
                return NotFound(platformId);
            }

            db.Platforms.Remove(platform);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            var (connection, raw) = Raw(db, transaction);
            await outbox.WriteAsync(connection, raw, PlatformDeleted.Definition, tenant.OrganizationId, projectId, null,
                new PlatformDeleted(platform.Id, projectId, platform.Type.ToName(), platform.Identifier), now, cancellationToken).ConfigureAwait(false);
            await audit.WriteAsync(connection, raw, new AuditEntry(PlatformDeleted.EventType, "platform", platform.Id.ToString(),
                AuditDiff.Of(Fields(platform), null), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            return NotFound(platformId);
        }

        if (!dryRun.Active)
        {
            await origins.RefreshAfterChangeAsync(cancellationToken).ConfigureAwait(false);
        }

        return ApiResults.NoContent();
    }

    /// <summary>Reads the platform under its row lock: changes of one platform take turns, so each answers and records what is stored.</summary>
    private static Task<Platform?> LockAsync(ProjectsDbContext db, PlatformId platformId, CancellationToken cancellationToken) =>
        db.Platforms.FromSql($"SELECT * FROM projects.platforms WHERE id = {platformId.Value} FOR NO KEY UPDATE").SingleOrDefaultAsync(cancellationToken);

    private static ProblemResult NotFound(PlatformId platformId) =>
        ProjectsErrors.PlatformNotFound.Problem($"The project has no platform with the ID {platformId}.");

    /// <summary>The project the tenant context names: set by the Projects <c>Identify</c> stage before any marked endpoint runs.</summary>
    public static ProjectId ProjectOf(ITenantContext tenant) =>
        tenant.ProjectId ?? throw new InvalidOperationException("A platform endpoint ran with no project in the tenant context.");

    public static (NpgsqlConnection Connection, NpgsqlTransaction Transaction) Raw(ProjectsDbContext db, IDbContextTransaction transaction) =>
        ((NpgsqlConnection)db.Database.GetDbConnection(), (NpgsqlTransaction)transaction.GetDbTransaction());

    public static IReadOnlyList<(string Name, object? Value)> Fields(Platform platform) =>
        [("type", platform.Type.ToName()), ("name", platform.Name), ("identifier", platform.Identifier)];

    public static bool IsIdentifierTaken(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: ProjectsDbContext.PlatformIdentifierIndex };

    public static ProblemResult IdentifierTaken(PlatformType type, string identifier) =>
        ProjectsErrors.PlatformIdentifierTaken.Problem($"The project already has a {type.ToName()} platform with the identifier {identifier}.");
}
