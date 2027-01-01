using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Modules.Email.Messages;
using Orvano.Modules.Email.Persistence;
using Orvano.Modules.Email.Sends;
using Orvano.Modules.Email.Smtp;
using Orvano.Modules.Email.Templates;
using Orvano.Modules.Email.Topics;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Email.AppTemplates;

/// <summary>An app email template: reusable content a send names by its key.</summary>
/// <param name="Id">The template's ID.</param>
/// <param name="Key">Its key, such as <c>order-shipped</c>: how a send names it. It never changes.</param>
/// <param name="Name">Its name, for people.</param>
/// <param name="Description">What it is for, or <see langword="null"/>.</param>
/// <param name="Subject">The subject, with its variables as written.</param>
/// <param name="Text">The plain text body.</param>
/// <param name="Html">The HTML body, or <see langword="null"/> for a text only email.</param>
/// <param name="Variables">The custom variables it uses, sorted: a send with it gives each a value.</param>
/// <param name="TopicOnly">Whether it uses <c>{{topic_name}}</c> or <c>{{unsubscribe_url}}</c>, so only a topic send may use it.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="UpdatedAt">When it last changed.</param>
internal sealed record EmailTemplate(EmailTemplateId Id, string Key, string Name, string? Description, string Subject, string Text, string? Html,
    IReadOnlyList<string> Variables, bool TopicOnly, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static EmailTemplate From(AppTemplate t) =>
        new(t.Id, t.Key, t.Name, t.Description, t.Subject, t.Text, t.Html, t.Variables, t.TopicOnly, t.CreatedAt, t.UpdatedAt);
}

/// <summary>An app email template in a list, without its bodies.</summary>
/// <param name="Id">The template's ID.</param>
/// <param name="Key">Its key.</param>
/// <param name="Name">Its name.</param>
/// <param name="Description">What it is for, or <see langword="null"/>.</param>
/// <param name="Subject">The subject, with its variables as written.</param>
/// <param name="Variables">The custom variables it uses, sorted.</param>
/// <param name="TopicOnly">Whether only a topic send may use it.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="UpdatedAt">When it last changed.</param>
internal sealed record EmailTemplateSummary(EmailTemplateId Id, string Key, string Name, string? Description, string Subject, IReadOnlyList<string> Variables,
    bool TopicOnly, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static EmailTemplateSummary From(AppTemplate t) => new(t.Id, t.Key, t.Name, t.Description, t.Subject, t.Variables, t.TopicOnly, t.CreatedAt, t.UpdatedAt);
}

/// <summary>A new app email template.</summary>
internal sealed class CreateTemplateRequest
{
    /// <summary>The key: 1 to 63 of a to z, 0 to 9, _ and -, starting with a letter or digit, such as <c>order-shipped</c>. It never changes.</summary>
    [Required(AllowEmptyStrings = true)]
    public required string Key { get; init; }

    /// <summary>The name, 1 to 100 characters.</summary>
    [Required(AllowEmptyStrings = true)]
    public required string Name { get; init; }

    /// <summary>What it is for, at most 500 characters.</summary>
    public string? Description { get; init; }

    /// <summary>The subject, 1 to 200 characters on one line. May use <c>{{app_name}}</c>, <c>{{email}}</c>, <c>{{topic_name}}</c>, <c>{{unsubscribe_url}}</c> and your own variables, such as <c>{{order_id}}</c>.</summary>
    [Required(AllowEmptyStrings = true)]
    public required string Subject { get; init; }

    /// <summary>The plain text body, 1 to 50,000 characters, with the same variables.</summary>
    [Required(AllowEmptyStrings = true)]
    public required string Text { get; init; }

    /// <summary>The HTML body, 1 to 100,000 characters, with the same variables (each value is HTML encoded). Leave it out for a text only email.</summary>
    public string? Html { get; init; }
}

/// <summary>A change to a template. Send only the fields to change; the key never changes.</summary>
internal sealed class UpdateTemplateRequest
{
    /// <summary>The name, 1 to 100 characters.</summary>
    public Optional<string?> Name { get; init; }

    /// <summary>What it is for, at most 500 characters; <see langword="null"/> clears it.</summary>
    public Optional<string?> Description { get; init; }

    /// <summary>The subject, 1 to 200 characters on one line.</summary>
    public Optional<string?> Subject { get; init; }

    /// <summary>The plain text body, 1 to 50,000 characters.</summary>
    public Optional<string?> Text { get; init; }

    /// <summary>The HTML body, 1 to 100,000 characters; <see langword="null"/> clears it.</summary>
    public Optional<string?> Html { get; init; }
}

/// <summary>Sample values for a template test.</summary>
internal sealed class TestTemplateRequest
{
    /// <summary>Values for the template's custom variables; a variable without one shows as <c>[name]</c>.</summary>
    public EmailVariables? Variables { get; init; }
}

/// <summary>What a template test send answers (spec 0056, AC-4; spec 0067, AC-7).</summary>
/// <param name="To">The address it went to: the caller's own account email, or null for an agent, which never learns its issuer's address.</param>
/// <param name="SentAt">When it went out, or null in a dry run.</param>
internal sealed record TemplateTestBody(string? To, DateTimeOffset? SentAt);

/// <summary>Names the logger of the template endpoints.</summary>
internal sealed class AppTemplateEndpointsLog;

/// <summary>
/// The app email template operations of spec 0056 (AC-1 to AC-4), mapped twice over the same handlers: on
/// <c>/v1/templates</c> as <c>server</c> operations (<c>template.*</c>) and on <c>/v1/email/templates</c> as
/// <c>management</c> operations (<c>email_template.*</c>, viewer reads, developer changes), plus the console's test send.
/// </summary>
internal static partial class AppTemplateEndpoints
{
    private static readonly ErrorDefinition[] ProjectCodes = [ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound];

    private const string ListTool = """
        List the project's app email templates by key, one page at a time (limit 1 to 200, default 50; pass next_cursor as cursor): each one's key, name, description, its own variables and updated_at, without its subject or bodies. Make one with create_email_template; check how one looks with send_test_email.
        """;

    private const string CreateTool = """
        Create an app email template, for sends to name by its key. Inputs: key (1 to 63 of a to z, 0 to 9, _ and -, starting with a letter or digit, such as order-shipped; it never changes), name (1 to 100 characters), description (optional, at most 500), subject (1 to 200 characters on one line), text (the plain text body, 1 to 50,000 characters) and html (optional, 1 to 100,000 characters; leave it out for a text only email). Subject and bodies may use {{app_name}}, {{email}}, {{topic_name}}, {{unsubscribe_url}} and your own variables, such as {{order_id}}: lowercase letters, digits and _, starting with a letter; each value is HTML encoded in the HTML body and never read as a template. A project holds at most 200 templates. Answers the template with its variables. Try it first with dry_run: true, then send it to your issuer with send_test_email.
        """;

    private const string TestTool = """
        Send one saved app email template now, as a test, to the console account of the person who issued this agent token (never to an address you name, and the answer's to is null so their address stays private). Inputs: key, and variables (optional, an object of your own variables' values, such as {"order_id": "1042"}; any left out get sample values). Needs SMTP set up for the project or the instance. An agent token may send 10 tests an hour; past that the answer is rate_limit.exceeded with retry_after. Answers sent_at. Try it with dry_run: true to check the template renders without sending.
        """;

    public static void MapServer(RouteGroupBuilder templates)
    {
        templates.MapGet("", ListAsync).RequiresScope(ApiScopes.EmailRead)
            .WithName("template.list").WithSummary("List the project's email templates, by key, without their bodies.").WithErrors(ProjectCodes)
            .McpTool("list_email_templates", "List email templates", ListTool);
        templates.MapPost("", CreateAsync).RequiresScope(ApiScopes.EmailWrite)
            .WithName("template.create").WithSummary("Create an email template with your own variables, such as {{order_id}}, for sends to name by key.")
            .WithErrors([.. ProjectCodes, EmailErrors.TemplateExists, EmailErrors.TemplateLimitReached])
            .McpTool("create_email_template", "Create an email template", CreateTool);
        templates.MapGet("/{key}", GetAsync).RequiresScope(ApiScopes.EmailRead)
            .WithName("template.get").WithSummary("Get one email template by its key.").WithErrors([.. ProjectCodes, EmailErrors.TemplateNotFound]);
        templates.MapPatch("/{key}", UpdateAsync).RequiresScope(ApiScopes.EmailWrite)
            .WithName("template.update").WithSummary("Change a template's name, description, subject, text or HTML. Its key never changes; sends already made keep their copy.")
            .WithErrors([.. ProjectCodes, EmailErrors.TemplateNotFound]);
        templates.MapDelete("/{key}", DeleteAsync).RequiresScope(ApiScopes.EmailWrite)
            .WithName("template.delete").WithSummary("Delete an email template. Sends already made with it still go out.")
            .WithErrors([.. ProjectCodes, EmailErrors.TemplateNotFound]);
    }

    public static void MapManagement(RouteGroupBuilder templates)
    {
        templates.MapGet("", ListAsync).RequiresRole(ApiRole.Viewer)
            .WithName("email_template.list").WithSummary("List the project's email templates, by key, without their bodies.").WithErrors(ProjectCodes);
        templates.MapPost("", CreateAsync).RequiresRole(ApiRole.Developer)
            .WithName("email_template.create").WithSummary("Create an email template with your own variables, such as {{order_id}}, for sends to name by key.")
            .WithErrors([.. ProjectCodes, EmailErrors.TemplateExists, EmailErrors.TemplateLimitReached, AccessErrors.CsrfFailed]);
        templates.MapGet("/{key}", GetAsync).RequiresRole(ApiRole.Viewer)
            .WithName("email_template.get").WithSummary("Get one email template by its key.").WithErrors([.. ProjectCodes, EmailErrors.TemplateNotFound]);
        templates.MapPatch("/{key}", UpdateAsync).RequiresRole(ApiRole.Developer)
            .WithName("email_template.update").WithSummary("Change a template's name, description, subject, text or HTML. Its key never changes; sends already made keep their copy.")
            .WithErrors([.. ProjectCodes, EmailErrors.TemplateNotFound, AccessErrors.CsrfFailed]);
        templates.MapDelete("/{key}", DeleteAsync).RequiresRole(ApiRole.Developer)
            .WithName("email_template.delete").WithSummary("Delete an email template. Sends already made with it still go out.")
            .WithErrors([.. ProjectCodes, EmailErrors.TemplateNotFound, AccessErrors.CsrfFailed]);
        templates.MapPost("/{key}/test", TestAsync).RequiresRole(ApiRole.Developer).AllowsAgents(ApiScopes.EmailWrite)
            .WithName("email_template.test").WithSummary("Send the saved template, with sample values, to your own account email (an agent's goes to the person who issued it).")
            .WithErrors([.. ProjectCodes, EmailErrors.TemplateNotFound, EmailErrors.SmtpNotConfigured, EmailErrors.SendFailed, AccessErrors.CsrfFailed])
            .McpTool("send_test_email", "Send a test email", TestTool);
    }

    private static async Task<Ok<Page<EmailTemplateSummary>>> ListAsync(PageRequest page, ITenantContext tenant, NpgsqlDataSource database, CancellationToken cancellationToken)
    {
        var after = page.AfterKeys(1) is { } keys ? TopicEndpoints.StringKey(keys[0]) : null;
        var project = TopicEndpoints.ProjectOf(tenant);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        var templates = await AppTemplateStore.ListAsync(connection, transaction, project, after, page.Limit + 1, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage([.. templates.Select(EmailTemplateSummary.From)], t => [t.Key]));
    }

    private static async Task<Results<Ok<EmailTemplate>, ProblemResult>> GetAsync([FromRoute(Name = "key")] string key, ITenantContext tenant, NpgsqlDataSource database,
        CancellationToken cancellationToken)
    {
        var project = TopicEndpoints.ProjectOf(tenant);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        var template = await AppTemplateStore.FindAsync(connection, transaction, project, key, "", cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return template is null ? NotFound(key) : TypedResults.Ok(EmailTemplate.From(template));
    }

    private static async Task<Results<Created<EmailTemplate>, ProblemResult>> CreateAsync(
        CreateTemplateRequest request,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IProjectDirectory projects,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        IOptions<EmailOptions> options,
        TimeProvider time,
        ILogger<AppTemplateEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var errors = new List<FieldError>();
        AppTemplateRules.CheckKey(request.Key, errors);
        var name = AppTemplateRules.CheckName(request.Name, errors);
        TopicRules.CheckDescription(request.Description, out var description, errors);
        AppTemplateRules.CheckContent(request.Subject, request.Text, request.Html, topicAllowed: true, errors);
        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        var project = TopicEndpoints.ProjectOf(tenant);
        var now = time.GetUtcNow();
        var template = new AppTemplate(EmailTemplateId.New(), request.Key, name!, description, request.Subject, request.Text, request.Html, now, now);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false))
        {
            return ProjectErrors.ProjectNotFound.Problem($"The project {project} no longer exists.");
        }

        await EmailSql.LockAsync(connection, transaction, AppTemplateStore.LockName(project), cancellationToken).ConfigureAwait(false);
        var limit = options.Value.Templates.MaxPerProject;
        if (await AppTemplateStore.CountAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false) >= limit)
        {
            return EmailErrors.TemplateLimitReached.Problem($"The project already has {limit} email templates, the most this instance allows (Email:Templates:MaxPerProject).");
        }

        if (!await AppTemplateStore.InsertAsync(connection, transaction, project, template, cancellationToken).ConfigureAwait(false))
        {
            return EmailErrors.TemplateExists.Problem($"The project already has an email template with the key {template.Key}.");
        }

        await outbox.WriteAsync(connection, transaction, EmailTemplateChanged.Created, tenant.OrganizationId, project, null,
            new EmailTemplateChanged(project, template.Id, template.Key, []), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(EmailTemplateChanged.CreatedType, "email_template", template.Id.ToString(),
            AuditDiff.Of(null, template.AuditFields()), tenant.OrganizationId, project, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            Log.Changed(logger, "created", template.Id, project);
        }

        return ApiResults.Created($"{LocationBase(tenant)}/{template.Key}", EmailTemplate.From(template));
    }

    private static async Task<Results<Ok<EmailTemplate>, ProblemResult>> UpdateAsync(
        [FromRoute(Name = "key")] string key,
        UpdateTemplateRequest request,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        TimeProvider time,
        ILogger<AppTemplateEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.Name.HasValue && !request.Description.HasValue && !request.Subject.HasValue && !request.Text.HasValue && !request.Html.HasValue)
        {
            return PlatformErrors.ValidationFailed.Problem([new FieldError("body", "body", "required", "Send at least one field.")]);
        }

        var errors = new List<FieldError>();
        string? name = null;
        if (request.Name.HasValue)
        {
            name = AppTemplateRules.CheckName(request.Name.Value, errors);
        }

        string? description = null;
        if (request.Description.HasValue)
        {
            TopicRules.CheckDescription(request.Description.Value, out description, errors);
        }

        if (request.Subject.HasValue && request.Subject.Value is null)
        {
            errors.Add(new FieldError("body", "subject", "required", "A template always has a subject; leave it out to keep it."));
        }

        if (request.Text.HasValue && request.Text.Value is null)
        {
            errors.Add(new FieldError("body", "text", "required", "A template always has a text body; leave it out to keep it."));
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        var project = TopicEndpoints.ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        var current = await AppTemplateStore.FindAsync(connection, transaction, project, key, "FOR UPDATE", cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            return NotFound(key);
        }

        var next = current with
        {
            Name = request.Name.HasValue ? name! : current.Name,
            Description = request.Description.HasValue ? description : current.Description,
            Subject = request.Subject.HasValue ? request.Subject.Value! : current.Subject,
            Text = request.Text.HasValue ? request.Text.Value! : current.Text,
            Html = request.Html.HasValue ? request.Html.Value : current.Html,
        };

        // AC-2: the rules apply to the whole template after the change, so 51 names across fields is caught here.
        AppTemplateRules.CheckContent(next.Subject, next.Text, next.Html, topicAllowed: true, errors);
        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        var changed = new List<string>();
        AddIfChanged(changed, "name", current.Name, next.Name);
        AddIfChanged(changed, "description", current.Description, next.Description);
        AddIfChanged(changed, "subject", current.Subject, next.Subject);
        AddIfChanged(changed, "text", current.Text, next.Text);
        AddIfChanged(changed, "html", current.Html, next.Html);
        if (changed.Count == 0)
        {
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(EmailTemplate.From(current));
        }

        next = next with { UpdatedAt = now };
        await AppTemplateStore.UpdateAsync(connection, transaction, next, cancellationToken).ConfigureAwait(false);
        var before = current.AuditFields().Where(f => changed.Contains(f.Name)).ToList();
        var after = next.AuditFields().Where(f => changed.Contains(f.Name)).ToList();
        await outbox.WriteAsync(connection, transaction, EmailTemplateChanged.Updated, tenant.OrganizationId, project, null,
            new EmailTemplateChanged(project, next.Id, next.Key, changed), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(EmailTemplateChanged.UpdatedType, "email_template", next.Id.ToString(),
            AuditDiff.Of([.. before, ("changed", null)], [.. after, ("changed", string.Join(",", changed))]), tenant.OrganizationId, project, now),
            cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            Log.Changed(logger, "updated", next.Id, project);
        }

        return TypedResults.Ok(EmailTemplate.From(next));
    }

    private static async Task<Results<NoContent, ProblemResult>> DeleteAsync(
        [FromRoute(Name = "key")] string key,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        TimeProvider time,
        ILogger<AppTemplateEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        var project = TopicEndpoints.ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        var template = await AppTemplateStore.FindAsync(connection, transaction, project, key, "FOR UPDATE", cancellationToken).ConfigureAwait(false);
        if (template is null)
        {
            return NotFound(key);
        }

        await AppTemplateStore.DeleteAsync(connection, transaction, template.Id, cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, transaction, EmailTemplateChanged.Deleted, tenant.OrganizationId, project, null,
            new EmailTemplateChanged(project, template.Id, template.Key, []), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(EmailTemplateChanged.DeletedType, "email_template", template.Id.ToString(),
            AuditDiff.Of(template.AuditFields(), null), tenant.OrganizationId, project, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            Log.Changed(logger, "deleted", template.Id, project);
        }

        return ApiResults.NoContent();
    }

    private static async Task<Results<Ok<TemplateTestBody>, ProblemResult>> TestAsync(
        [FromRoute(Name = "key")] string key,
        TestTemplateRequest request,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IProjectDirectory projects,
        IAccountDirectory accounts,
        SmtpSettingsReader reader,
        SmtpSender sender,
        PublicUrl publicUrl,
        IDryRunContext dryRun,
        EmailMetrics metrics,
        AgentTestGate agentTests,
        IOptions<EmailOptions> options,
        HttpContext http,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var errors = new List<FieldError>();
        var values = SendVariables.Check(request.Variables, errors);
        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        var projectId = TopicEndpoints.ProjectOf(tenant);
        // AC-4: only to the caller's own account email, as auth_template.test (spec 0017, AC-10). Spec 0067, AC-7: an
        // agent's goes to its issuer's, which it never learns, at most Email:Templates:AgentTestsPerHour an hour;
        // a dry run sends nothing and does not count, a failed send does.
        var agent = tenant.Actor.Type == ActorType.Agent ? http.AgentCallerOf() : null;
        var recipient = tenant.Actor switch
        {
            { Type: ActorType.Account, Id: { } accountId } => AccountId.From(accountId),
            { Type: ActorType.Agent } when agent is not null => agent.IssuedBy,
            _ => (AccountId?)null,
        };
        var account = recipient is { } id ? await accounts.GetAsync(id, cancellationToken).ConfigureAwait(false) : null;
        if (account is null)
        {
            return PlatformErrors.AuthForbidden.Problem(agent is null
                ? "A template test goes to your own account email, and this caller has no console account."
                : "A template test goes to the email of the person who issued this agent token, and their console account is gone.");
        }

        if (agent is not null && !dryRun.Active && agentTests.Count(agent.Id, time.GetUtcNow()) is { } wait)
        {
            http.Response.Headers.RetryAfter = wait.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return PlatformErrors.RateLimitExceeded.Problem(
                $"An agent token may send {options.Value.Templates.AgentTestsPerHour} template tests an hour.", "Wait for the time Retry-After names.");
        }

        var shownTo = agent is null ? account.Email : null;

        var project = await projects.FindAsync(projectId, cancellationToken).ConfigureAwait(false);
        if (project is null)
        {
            return ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");
        }

        EffectiveSettings? settings;
        AppTemplate? template;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await EmailSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            template = await AppTemplateStore.FindAsync(connection, transaction, projectId, key, "", cancellationToken).ConfigureAwait(false);
            settings = await EffectiveSmtp.ReadAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (template is null)
        {
            return NotFound(key);
        }

        if (settings is null)
        {
            return SmtpSettingsEndpoints.NotConfigured();
        }

        if (dryRun.Active)
        {
            return TypedResults.Ok(new TemplateTestBody(shownTo, null));
        }

        var all = SendVariables.ForTest(values, template.Variables);
        all["app_name"] = project.Name;
        all["email"] = account.Email;
        all["topic_name"] = SampleTopicName;
        all["unsubscribe_url"] = publicUrl.Origin + SampleUnsubscribePath;
        var email = TemplateRenderer.Render(template.Subject, template.Html ?? "", template.Text, all);
        var message = MessageBuilder.Build(SendNames.FromName(settings, project.Name), settings.Settings.FromAddress, account.Email, email,
            MessageBuilder.FreshMessageId(settings.Settings.FromAddress), time.GetUtcNow());
        var (problem, sentAt) = await SmtpSettingsEndpoints.DeliverAsync(reader, sender, metrics, time, settings, message, "template_test",
            redactFor: agent is null ? null : account.Email, cancellationToken).ConfigureAwait(false);
        return problem is null ? TypedResults.Ok(new TemplateTestBody(shownTo, sentAt)) : problem;
    }

    /// <summary>The topic name a template test shows (AC-4).</summary>
    public const string SampleTopicName = "Sample topic";

    /// <summary>The unsubscribe link a template test shows: the page says the link no longer works (AC-4).</summary>
    public const string SampleUnsubscribePath = "/console/unsubscribe/#token=sample";

    internal static ProblemResult NotFound(string key) => EmailErrors.TemplateNotFound.Problem($"The project has no email template with the key {key}.");

    private static void AddIfChanged(List<string> changed, string field, string? before, string? after)
    {
        if (!string.Equals(before, after, StringComparison.Ordinal))
        {
            changed.Add(field);
        }
    }

    private static string LocationBase(ITenantContext tenant) => tenant.Actor.Type == ActorType.Account ? "/v1/email/templates" : "/v1/templates";

    private static partial class Log
    {
        [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Email template {TemplateId} {Change} in project {ProjectId}")]
        public static partial void Changed(ILogger logger, string change, EmailTemplateId templateId, ProjectId projectId);
    }
}
