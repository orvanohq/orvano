using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Modules.Email.Messages;
using Orvano.Modules.Email.Persistence;
using Orvano.Modules.Email.Sends;
using Orvano.Modules.Email.Smtp;
using Orvano.Wire;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Email.Templates;

/// <summary>A variable a template may use.</summary>
/// <param name="Name">Its name, written <c>{{name}}</c> in the template.</param>
/// <param name="Required">Whether the HTML and the text must both contain it.</param>
internal sealed record TemplateVariableBody(string Name, bool Required);

/// <summary>One auth email template: the project's own version, or the built in default.</summary>
/// <param name="Kind"><c>verification</c>, <c>magic_link</c>, <c>passcode</c> or <c>password_reset</c>.</param>
/// <param name="Subject">The subject line.</param>
/// <param name="Html">The HTML part.</param>
/// <param name="Text">The plain text part.</param>
/// <param name="Customized">Whether the project edited it; <see langword="false"/> means the built in default.</param>
/// <param name="UpdatedAt">When the project last edited it, or <see langword="null"/> for the default.</param>
/// <param name="Variables">The variables it may use, the required one first.</param>
internal sealed record AuthTemplateBody(string Kind, string Subject, string Html, string Text, bool Customized, DateTimeOffset? UpdatedAt, IReadOnlyList<TemplateVariableBody> Variables)
{
    public static AuthTemplateBody From(AuthEmailKind kind, StoredTemplate? stored)
    {
        var content = stored?.Content ?? BuiltInTemplates.For(kind);
        return new AuthTemplateBody(kind.ToName(), content.Subject, content.Html, content.Text, stored is not null, stored?.UpdatedAt,
            [.. TemplateRules.VariablesOf(kind).Select(v => new TemplateVariableBody(v.Name, v.Required))]);
    }
}

/// <summary>The project's four auth email templates.</summary>
/// <param name="Templates">The four, in the order <c>verification</c>, <c>magic_link</c>, <c>passcode</c>, <c>password_reset</c>.</param>
/// <param name="SmtpConfigured">Whether the project or the instance has SMTP settings (spec 0054, AC-22). Without them no auth email can be sent.</param>
internal sealed record AuthTemplateListBody(IReadOnlyList<AuthTemplateBody> Templates, bool SmtpConfigured);

/// <summary>The fields to change. The first edit copies any field not sent from the built in default.</summary>
internal sealed class UpdateAuthTemplateRequest
{
    /// <summary>The subject line: 1 to 200 characters, one line.</summary>
    public Optional<string> Subject { get; init; }

    /// <summary>The HTML part: 1 to 100,000 characters, with the kind's required variable.</summary>
    public Optional<string> Html { get; init; }

    /// <summary>The plain text part: 1 to 50,000 characters, with the kind's required variable.</summary>
    public Optional<string> Text { get; init; }

    public bool IsEmpty() => !Subject.HasValue && !Html.HasValue && !Text.HasValue;
}

/// <summary>Names the logger of the template endpoints.</summary>
internal sealed class AuthTemplateEndpointsLog;

/// <summary>
/// <c>/v1/email/auth_templates</c> (spec 0017, "API surface"): the project's four auth emails. Reads for any member;
/// edit, reset and test for a developer or admin. Every row is read and written under the project's wall.
/// </summary>
internal static partial class AuthTemplateEndpoints
{
    public static void Map(RouteGroupBuilder templates)
    {
        templates.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("auth_template.list")
            .WithSummary("List the project's four auth email templates, each its own version or the built in default, and whether SMTP is set up.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound);

        templates.MapGet("/{kind}", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("auth_template.get")
            .WithSummary("Get one of the project's auth email templates.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, EmailErrors.TemplateNotFound);

        templates.MapPatch("/{kind}", UpdateAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("auth_template.update")
            .WithSummary("Edit one of the project's auth emails. Only the kind's variables are allowed, and the required one must be in the HTML and the text.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, EmailErrors.TemplateNotFound, AccessErrors.CsrfFailed);

        templates.MapDelete("/{kind}", ResetAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("auth_template.reset")
            .WithSummary("Remove the project's version of an auth email, so the built in default is used again.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, EmailErrors.TemplateNotFound, AccessErrors.CsrfFailed);

        templates.MapPost("/{kind}/test", TestAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("auth_template.test")
            .WithSummary("Send the project's current version of an auth email, with sample values, to your own account email.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, EmailErrors.TemplateNotFound, EmailErrors.SmtpNotConfigured,
                EmailErrors.SendFailed, AccessErrors.CsrfFailed);
    }

    private static async Task<Ok<AuthTemplateListBody>> ListAsync(ITenantContext tenant, NpgsqlDataSource database, CancellationToken cancellationToken)
    {
        var projectId = ProjectOf(tenant);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var stored = await AuthTemplateStore.ReadAllAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var configured = await EffectiveSmtp.ReadAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false) is not null;
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(new AuthTemplateListBody(
            [.. TemplateKinds.All.Select(k => AuthTemplateBody.From(k, stored.GetValueOrDefault(k)))], configured));
    }

    private static async Task<Results<Ok<AuthTemplateBody>, ProblemResult>> GetAsync(
        [FromRoute(Name = "kind")] string kind,
        ITenantContext tenant,
        NpgsqlDataSource database,
        CancellationToken cancellationToken)
    {
        if (!TemplateKinds.TryParse(kind, out var parsed))
        {
            return NotFound(kind);
        }

        var projectId = ProjectOf(tenant);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var stored = await AuthTemplateStore.ReadAsync(connection, transaction, projectId, parsed, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(AuthTemplateBody.From(parsed, stored));
    }

    private static async Task<Results<Ok<AuthTemplateBody>, ProblemResult>> UpdateAsync(
        [FromRoute(Name = "kind")] string kind,
        UpdateAuthTemplateRequest request,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IProjectDirectory projects,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        TimeProvider time,
        ILogger<AuthTemplateEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!TemplateKinds.TryParse(kind, out var parsed))
        {
            return NotFound(kind);
        }

        if (request.IsEmpty())
        {
            return PlatformErrors.ValidationFailed.Problem([new FieldError("body", "body", "required", "Send at least one field.")]);
        }

        var nulls = new List<FieldError>();
        foreach (var (name, field) in new[] { ("subject", request.Subject), ("html", request.Html), ("text", request.Text) })
        {
            if (field.HasValue && field.Value is null)
            {
                nulls.Add(new FieldError("body", name, "required", $"The {name} cannot be null. Leave it out to keep it."));
            }
        }

        if (nulls.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. nulls]);
        }

        var (projectId, organizationId) = TenantOf(tenant);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");
        }

        await EmailSql.LockAsync(connection, transaction, AuthTemplateStore.LockName(projectId, parsed), cancellationToken).ConfigureAwait(false);
        var stored = await AuthTemplateStore.ReadAsync(connection, transaction, projectId, parsed, cancellationToken).ConfigureAwait(false);
        var current = stored?.Content ?? BuiltInTemplates.For(parsed);
        var next = new TemplateContent(request.Subject.Or(current.Subject), request.Html.Or(current.Html), request.Text.Or(current.Text));
        var errors = new List<FieldError>();
        if (!TemplateRules.Check(parsed, next.Subject, next.Html, next.Text, errors))
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        if (stored is not null && next == stored.Content)
        {
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(AuthTemplateBody.From(parsed, stored));
        }

        List<string> changed = [.. new[] { ("subject", request.Subject.HasValue), ("html", request.Html.HasValue), ("text", request.Text.HasValue) }
            .Where(f => f.Item2).Select(f => f.Item1)];
        await AuthTemplateStore.SaveAsync(connection, transaction, projectId, parsed, next, now, cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, transaction, AuthTemplateUpdated.Definition, organizationId, projectId, null,
            new AuthTemplateUpdated(projectId, parsed.ToName(), changed), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(AuthTemplateUpdated.Type, "auth_template", parsed.ToName(),
            AuditDiff.Of([("subject", current.Subject), ("customized", stored is not null)], [("subject", next.Subject), ("customized", true)]),
            organizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            LogUpdated(logger, kind, projectId);
        }

        return TypedResults.Ok(AuthTemplateBody.From(parsed, new StoredTemplate(parsed, next, stored?.CreatedAt ?? now, now)));
    }

    private static async Task<Results<NoContent, ProblemResult>> ResetAsync(
        [FromRoute(Name = "kind")] string kind,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IProjectDirectory projects,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        TimeProvider time,
        ILogger<AuthTemplateEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        if (!TemplateKinds.TryParse(kind, out var parsed))
        {
            return NotFound(kind);
        }

        var (projectId, organizationId) = TenantOf(tenant);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");
        }

        await EmailSql.LockAsync(connection, transaction, AuthTemplateStore.LockName(projectId, parsed), cancellationToken).ConfigureAwait(false);
        var subject = await AuthTemplateStore.DeleteAsync(connection, transaction, projectId, parsed, cancellationToken).ConfigureAwait(false);
        if (subject is null)
        {
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            return ApiResults.NoContent();
        }

        await outbox.WriteAsync(connection, transaction, AuthTemplateReset.Definition, organizationId, projectId, null,
            new AuthTemplateReset(projectId, parsed.ToName()), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(AuthTemplateReset.Type, "auth_template", parsed.ToName(),
            AuditDiff.Of([("subject", subject), ("customized", true)], [("customized", false)]), organizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            LogReset(logger, kind, projectId);
        }

        return ApiResults.NoContent();
    }

    private static async Task<Results<Ok<TestEmailBody>, ProblemResult>> TestAsync(
        [FromRoute(Name = "kind")] string kind,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IProjectDirectory projects,
        IAccountDirectory accounts,
        SmtpSettingsReader reader,
        SmtpSender sender,
        IDryRunContext dryRun,
        EmailMetrics metrics,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (!TemplateKinds.TryParse(kind, out var parsed))
        {
            return NotFound(kind);
        }

        var projectId = ProjectOf(tenant);
        // AC-10: only to the caller's own account email, so a developer cannot mail arbitrary HTML to anyone.
        var account = tenant.Actor is { Type: ActorType.Account, Id: { } accountId }
            ? await accounts.GetAsync(AccountId.From(accountId), cancellationToken).ConfigureAwait(false)
            : null;
        if (account is null)
        {
            return PlatformErrors.AuthForbidden.Problem("A template test goes to your own account email, and this caller has no console account.");
        }

        var project = await projects.FindAsync(projectId, cancellationToken).ConfigureAwait(false);
        if (project is null)
        {
            return ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");
        }

        EffectiveSettings? settings;
        StoredTemplate? stored;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await EmailSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            settings = await EffectiveSmtp.ReadAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            stored = await AuthTemplateStore.ReadAsync(connection, transaction, projectId, parsed, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (settings is null)
        {
            return SmtpSettingsEndpoints.NotConfigured();
        }

        if (dryRun.Active)
        {
            return TypedResults.Ok(new TestEmailBody(account.Email, null));
        }

        var content = stored?.Content ?? BuiltInTemplates.For(parsed);
        var email = TemplateRenderer.Render(content.Subject, content.Html, content.Text, SampleValues.For(parsed, project.Name, account.Email));
        var message = MessageBuilder.Build(SendNames.FromName(settings, project.Name), settings.Settings.FromAddress, account.Email, email,
            MessageBuilder.FreshMessageId(settings.Settings.FromAddress), time.GetUtcNow());
        return await SmtpSettingsEndpoints.SendAsync(reader, sender, metrics, time, settings, message, account.Email, "template_test", cancellationToken).ConfigureAwait(false);
    }

    private static ProjectId ProjectOf(ITenantContext tenant) =>
        tenant.ProjectId ?? throw new InvalidOperationException("RequiresProject sets the project before the handler runs.");

    private static (ProjectId ProjectId, OrganizationId OrganizationId) TenantOf(ITenantContext tenant) =>
        (ProjectOf(tenant), tenant.OrganizationId ?? throw new InvalidOperationException("A caller in a project has an organization."));

    private static ProblemResult NotFound(string kind) =>
        EmailErrors.TemplateNotFound.Problem($"There is no auth email template '{kind}'. Use verification, magic_link, passcode or password_reset.");

    [LoggerMessage(Level = LogLevel.Information, Message = "Updated the {Kind} auth email template in the project {ProjectId}")]
    private static partial void LogUpdated(ILogger logger, string kind, ProjectId projectId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reset the {Kind} auth email template in the project {ProjectId}")]
    private static partial void LogReset(ILogger logger, string kind, ProjectId projectId);
}
