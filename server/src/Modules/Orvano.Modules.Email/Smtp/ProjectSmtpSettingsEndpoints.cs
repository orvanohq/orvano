using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Email.Messages;
using Orvano.Modules.Email.Persistence;
using Orvano.Wire;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Email.Smtp;

/// <summary>Names the logger of the project SMTP endpoints.</summary>
internal sealed class ProjectSmtpSettingsEndpointsLog;

/// <summary>
/// <c>/v1/email/project_smtp</c> (spec 0054, AC-21): the project's own SMTP settings, with the same fields, rules and
/// answers as the instance's (spec 0017). Members read; only admins change them or send the test, which goes to the
/// caller's own account email.
/// </summary>
internal static partial class ProjectSmtpSettingsEndpoints
{
    private static readonly ErrorDefinition[] ProjectCodes = [ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound];

    public static void Map(RouteGroupBuilder smtp)
    {
        smtp.MapGet("", GetAsync).RequiresRole(ApiRole.Viewer)
            .WithName("project_smtp_settings.get")
            .WithSummary("Get the project's own SMTP settings. The password is never returned. Not configured means the project uses the instance's settings.")
            .WithErrors(ProjectCodes);
        smtp.MapPatch("", UpdateAsync).RequiresRole(ApiRole.Admin)
            .WithName("project_smtp_settings.update")
            .WithSummary("Save the project's own SMTP settings. The first save needs host, port, security and from_address; later saves change only the fields sent.")
            .WithErrors([.. ProjectCodes, AccessErrors.CsrfFailed]);
        smtp.MapDelete("", DeleteAsync).RequiresRole(ApiRole.Admin)
            .WithName("project_smtp_settings.delete")
            .WithSummary("Remove the project's own SMTP settings. The project's email then goes through the instance's settings.")
            .WithErrors([.. ProjectCodes, AccessErrors.CsrfFailed]);
        smtp.MapPost("/test", TestAsync).RequiresRole(ApiRole.Admin)
            .WithName("project_smtp_settings.test")
            .WithSummary("Send a test email through the project's own SMTP settings to your own account email.")
            .WithErrors([.. ProjectCodes, EmailErrors.SmtpNotConfigured, EmailErrors.SendFailed, AccessErrors.CsrfFailed]);
    }

    private static async Task<Ok<SmtpSettingsBody>> GetAsync(ITenantContext tenant, NpgsqlDataSource database, CancellationToken cancellationToken)
    {
        var project = ProjectOf(tenant);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        var settings = await ProjectSmtpSettingsStore.ReadAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(SmtpSettingsBody.From(settings));
    }

    private static async Task<Results<Ok<SmtpSettingsBody>, ProblemResult>> UpdateAsync(
        UpdateSmtpSettingsRequest request,
        ITenantContext tenant,
        NpgsqlDataSource database,
        ISecretProtector secrets,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        TimeProvider time,
        IOptions<EmailOptions> options,
        ILogger<ProjectSmtpSettingsEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var project = ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        await EmailSql.LockAsync(connection, transaction, ProjectSmtpSettingsStore.LockName(project), cancellationToken).ConfigureAwait(false);
        var current = await ProjectSmtpSettingsStore.ReadAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        var errors = new List<FieldError>();
        var draft = SmtpSettingsRules.Apply(current, request, errors);
        if (draft is null)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        // AC-21: a project's server is reached over the internet, so its email is always encrypted on the way. Settings
        // saved before this rule keep working until their next change.
        if (draft.Security == SmtpSecurity.None && !options.Value.Smtp.AllowPrivateHosts)
        {
            return PlatformErrors.ValidationFailed.Problem([new FieldError("body", "security", "encryption_required",
                "A project's own SMTP server needs an encrypted connection: choose starttls or tls.")]);
        }

        if (draft.Changed.Count == 0)
        {
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(SmtpSettingsBody.From(current));
        }

        var password = draft.Password switch
        {
            PasswordChange.Replace => await secrets.ProtectAsync(SecretScope.ForProject(project), ProjectSmtpSettingsStore.PasswordPurpose, draft.NewPassword!,
                SmtpSettings.PasswordContext, cancellationToken).ConfigureAwait(false),
            PasswordChange.Remove => null,
            _ => current?.ProtectedPassword,
        };
        var saved = new SmtpSettings(draft.Host, draft.Port, draft.Security, draft.Username, password, draft.FromAddress, draft.FromName, current?.CreatedAt ?? now, now);
        await ProjectSmtpSettingsStore.SaveAsync(connection, transaction, project, saved, cancellationToken).ConfigureAwait(false);

        IReadOnlyList<(string Name, object? Value)>? before = null;
        IReadOnlyList<(string Name, object? Value)> after = saved.AuditFields();
        if (current is not null)
        {
            var old = current.AuditFields();
            var differs = after.Where((field, i) => !Equals(field.Value, old[i].Value)).Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
            before = [.. old.Where(f => differs.Contains(f.Name))];
            after = [.. after.Where(f => differs.Contains(f.Name))];
        }

        await outbox.WriteAsync(connection, transaction, ProjectSmtpSettingsUpdated.Definition, tenant.OrganizationId, project, null,
            new ProjectSmtpSettingsUpdated(project, saved.Host, saved.Port, saved.Security.ToName(), saved.FromAddress, saved.HasPassword, draft.Changed), now,
            cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(ProjectSmtpSettingsUpdated.Type, "project_smtp_settings", project.ToString(),
            AuditDiff.Of(before, after), tenant.OrganizationId, project, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            Log.Saved(logger, project, saved.Host, saved.Port);
        }

        return TypedResults.Ok(SmtpSettingsBody.From(saved));
    }

    private static async Task<NoContent> DeleteAsync(
        ITenantContext tenant,
        NpgsqlDataSource database,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        TimeProvider time,
        ILogger<ProjectSmtpSettingsEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        var project = ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        await EmailSql.LockAsync(connection, transaction, ProjectSmtpSettingsStore.LockName(project), cancellationToken).ConfigureAwait(false);
        var current = await ProjectSmtpSettingsStore.ReadAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            return ApiResults.NoContent();
        }

        await ProjectSmtpSettingsStore.DeleteAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, transaction, ProjectSmtpSettingsDeleted.Definition, tenant.OrganizationId, project, null,
            new ProjectSmtpSettingsDeleted(project, current.Host, current.FromAddress), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(ProjectSmtpSettingsDeleted.Type, "project_smtp_settings", project.ToString(),
            AuditDiff.Of(current.AuditFields(), null), tenant.OrganizationId, project, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            Log.Removed(logger, project, current.Host);
        }

        return ApiResults.NoContent();
    }

    private static async Task<Results<Ok<TestEmailBody>, ProblemResult>> TestAsync(
        ITenantContext tenant,
        NpgsqlDataSource database,
        IAccountDirectory accounts,
        SmtpSettingsReader reader,
        SmtpSender sender,
        IDryRunContext dryRun,
        EmailMetrics metrics,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var project = ProjectOf(tenant);
        var account = tenant.Actor is { Type: ActorType.Account, Id: { } accountId }
            ? await accounts.GetAsync(AccountId.From(accountId), cancellationToken).ConfigureAwait(false)
            : null;
        if (account is null)
        {
            return PlatformErrors.AuthForbidden.Problem("The test goes to your own account email, and this caller has no console account.");
        }

        SmtpSettings? settings;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
            settings = await ProjectSmtpSettingsStore.ReadAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (settings is null)
        {
            return EmailErrors.SmtpNotConfigured.Problem("This project has no SMTP settings of its own.",
                "Save the project's SMTP settings first, or test the instance's in Instance settings, Email.");
        }

        if (dryRun.Active)
        {
            return TypedResults.Ok(new TestEmailBody(account.Email, null));
        }

        var email = new RenderedEmail(SmtpSettingsEndpoints.TestSubject, ProjectTestText, ProjectTestHtml);
        var message = MessageBuilder.Build(settings.FromName, settings.FromAddress, account.Email, email, MessageBuilder.FreshMessageId(settings.FromAddress),
            time.GetUtcNow());
        return await SmtpSettingsEndpoints.SendAsync(reader, sender, metrics, time, new EffectiveSettings(settings, project), message, account.Email, "smtp_test",
            cancellationToken).ConfigureAwait(false);
    }

    private static ProjectId ProjectOf(ITenantContext tenant) =>
        tenant.ProjectId ?? throw new InvalidOperationException("RequiresProject sets the project before the handler runs.");

    private const string ProjectTestText = "This is a test email from your Orvano project. If you can read it, the project's email will reach your users.";

    private const string ProjectTestHtml = """
        <!DOCTYPE html>
        <html lang="en"><head><meta charset="utf-8"><title>Orvano test email</title></head>
        <body style="margin:0;padding:24px;font-family:-apple-system,Segoe UI,Helvetica,Arial,sans-serif;color:#111827;background:#ffffff">
        <p style="margin:0 0 12px;font-size:16px;line-height:24px">This is a test email from your Orvano project.</p>
        <p style="margin:0;font-size:16px;line-height:24px">If you can read it, the project's email will reach your users.</p>
        </body></html>
        """;

    private static partial class Log
    {
        [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Project {ProjectId} SMTP settings saved: {Host}:{Port}")]
        public static partial void Saved(ILogger logger, ProjectId projectId, string host, int port);

        [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Project {ProjectId} SMTP settings removed (they pointed at {Host})")]
        public static partial void Removed(ILogger logger, ProjectId projectId, string host);
    }
}
