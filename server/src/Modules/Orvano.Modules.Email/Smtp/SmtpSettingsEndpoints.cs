using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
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
using Orvano.Wire.Errors;
using Orvano.Wire.Events;

namespace Orvano.Modules.Email.Smtp;

/// <summary>The instance's SMTP settings. The password is never returned; <c>has_password</c> says whether one is saved.</summary>
/// <param name="Configured">Whether settings are saved. Every other field but <c>has_password</c> is <see langword="null"/> when not.</param>
/// <param name="Host">The SMTP server.</param>
/// <param name="Port">Its port.</param>
/// <param name="Security"><c>none</c>, <c>starttls</c> or <c>tls</c>.</param>
/// <param name="Username">The username it signs in with, or <see langword="null"/> when it sends without signing in.</param>
/// <param name="HasPassword">Whether a password is saved.</param>
/// <param name="FromAddress">The address every email is sent from.</param>
/// <param name="FromName">The sender name of the test email, or <see langword="null"/>.</param>
/// <param name="UpdatedAt">When the settings last changed.</param>
internal sealed record SmtpSettingsBody(bool Configured, string? Host, int? Port, string? Security, string? Username, bool HasPassword, string? FromAddress, string? FromName, DateTimeOffset? UpdatedAt)
{
    public static SmtpSettingsBody From(SmtpSettings? settings) => settings is null
        ? new SmtpSettingsBody(false, null, null, null, null, false, null, null, null)
        : new SmtpSettingsBody(true, settings.Host, settings.Port, settings.Security.ToName(), settings.Username, settings.HasPassword, settings.FromAddress, settings.FromName, settings.UpdatedAt);
}

/// <summary>Where to send the test email.</summary>
internal sealed class SendTestEmailRequest
{
    /// <summary>The recipient, by the email rule: 3 to 254 characters with exactly one <c>@</c>.</summary>
    [Required(AllowEmptyStrings = true)]
    public required string To { get; init; }
}

/// <summary>A test email the SMTP server accepted.</summary>
/// <param name="To">Who it went to.</param>
/// <param name="SentAt">When the server accepted it; <see langword="null"/> in a dry run, which sends nothing.</param>
internal sealed record TestEmailBody(string To, DateTimeOffset? SentAt);

/// <summary>Names the logger of the SMTP settings endpoints.</summary>
internal sealed class SmtpSettingsEndpointsLog;

/// <summary>
/// <c>/v1/email/smtp</c> (spec 0017, "API surface"): read, save, remove and test the instance's one SMTP setting. Admins
/// only: it is an instance setting (spec 0011).
/// </summary>
internal static partial class SmtpSettingsEndpoints
{
    public const string TestSubject = "Orvano test email";

    public const string TestText = "This is a test email from your Orvano instance. If you can read it, auth emails will reach your users.";

    public const string PasswordUnreadable = "The saved SMTP password can no longer be read. Save it again.";

    public static void Map(RouteGroupBuilder smtp)
    {
        smtp.MapGet("", GetAsync)
            .RequiresRole(ApiRole.Admin)
            .WithName("smtp_settings.get")
            .WithSummary("Get the instance's SMTP settings. The password is never returned.");

        smtp.MapPatch("", UpdateAsync)
            .RequiresRole(ApiRole.Admin)
            .WithName("smtp_settings.update")
            .WithSummary("Save the instance's SMTP settings. The first save needs host, port, security and from_address; later saves change only the fields sent.")
            .WithErrors(AccessErrors.CsrfFailed);

        smtp.MapDelete("", DeleteAsync)
            .RequiresRole(ApiRole.Admin)
            .WithName("smtp_settings.delete")
            .WithSummary("Remove the instance's SMTP settings and their saved password. No email can be sent until they are saved again.")
            .WithErrors(AccessErrors.CsrfFailed);

        smtp.MapPost("/test", TestAsync)
            .RequiresRole(ApiRole.Admin)
            .WithName("smtp_settings.test")
            .WithSummary("Send a test email through the saved SMTP settings. A failure answers the SMTP server's own error.")
            .WithErrors(EmailErrors.SmtpNotConfigured, EmailErrors.SendFailed, AccessErrors.CsrfFailed);
    }

    private static async Task<Ok<SmtpSettingsBody>> GetAsync(NpgsqlDataSource database, CancellationToken cancellationToken) =>
        TypedResults.Ok(SmtpSettingsBody.From(await SmtpSettingsStore.ReadAsync(database, cancellationToken).ConfigureAwait(false)));

    private static async Task<Results<Ok<SmtpSettingsBody>, ProblemResult>> UpdateAsync(
        UpdateSmtpSettingsRequest request,
        NpgsqlDataSource database,
        ISecretProtector secrets,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        TimeProvider time,
        ILogger<SmtpSettingsEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.LockAsync(connection, transaction, SmtpSettingsStore.LockName, cancellationToken).ConfigureAwait(false);
        var current = await SmtpSettingsStore.ReadAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        var errors = new List<FieldError>();
        var draft = SmtpSettingsRules.Apply(current, request, errors);
        if (draft is null)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        if (draft.Changed.Count == 0)
        {
            // Nothing to change: nothing to write, and a retry with the same key answers the same.
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(SmtpSettingsBody.From(current));
        }

        var password = draft.Password switch
        {
            PasswordChange.Replace => await secrets.ProtectAsync(SecretScope.Instance, SmtpSettings.PasswordPurpose, draft.NewPassword!, SmtpSettings.PasswordContext, cancellationToken).ConfigureAwait(false),
            PasswordChange.Remove => null,
            _ => current?.ProtectedPassword,
        };
        var saved = new SmtpSettings(draft.Host, draft.Port, draft.Security, draft.Username, password, draft.FromAddress, draft.FromName, current?.CreatedAt ?? now, now);
        await SmtpSettingsStore.SaveAsync(connection, transaction, saved, cancellationToken).ConfigureAwait(false);

        IReadOnlyList<(string Name, object? Value)>? before = null;
        IReadOnlyList<(string Name, object? Value)> after = saved.AuditFields();
        if (current is not null)
        {
            var old = current.AuditFields();
            var differs = after.Where((field, i) => !Equals(field.Value, old[i].Value)).Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
            before = [.. old.Where(f => differs.Contains(f.Name))];
            after = [.. after.Where(f => differs.Contains(f.Name))];
        }

        await outbox.WriteAsync(connection, transaction, SmtpSettingsUpdated.Definition, null, null, null,
            new SmtpSettingsUpdated(saved.Host, saved.Port, saved.Security.ToName(), saved.FromAddress, saved.HasPassword, draft.Changed), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(SmtpSettingsUpdated.Type, "smtp_settings", null,
            AuditDiff.Of(before, after), null, null, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            Log.Saved(logger, saved.Host, saved.Port);
        }

        return TypedResults.Ok(SmtpSettingsBody.From(saved));
    }

    private static async Task<NoContent> DeleteAsync(
        NpgsqlDataSource database,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        TimeProvider time,
        ILogger<SmtpSettingsEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.LockAsync(connection, transaction, SmtpSettingsStore.LockName, cancellationToken).ConfigureAwait(false);
        var current = await SmtpSettingsStore.ReadAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            return ApiResults.NoContent();
        }

        await SmtpSettingsStore.DeleteAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, transaction, SmtpSettingsDeleted.Definition, null, null, null,
            new SmtpSettingsDeleted(current.Host, current.FromAddress), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(SmtpSettingsDeleted.Type, "smtp_settings", null,
            AuditDiff.Of(current.AuditFields(), null), null, null, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            Log.Removed(logger, current.Host);
        }

        return ApiResults.NoContent();
    }

    private static async Task<Results<Ok<TestEmailBody>, ProblemResult>> TestAsync(
        SendTestEmailRequest request,
        NpgsqlDataSource database,
        SmtpSettingsReader reader,
        SmtpSender sender,
        IDryRunContext dryRun,
        EmailMetrics metrics,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!EmailAddressRule.TryCheck(request.To, out var to, out var reason))
        {
            return PlatformErrors.ValidationFailed.Problem([new FieldError("body", "to", "invalid_format", reason)]);
        }

        var settings = await SmtpSettingsStore.ReadAsync(database, cancellationToken).ConfigureAwait(false);
        if (settings is null)
        {
            return NotConfigured();
        }

        if (dryRun.Active)
        {
            return TypedResults.Ok(new TestEmailBody(to, null));
        }

        var email = new RenderedEmail(TestSubject, TestText, TestHtml);
        var message = MessageBuilder.Build(settings.FromName, settings.FromAddress, to, email, MessageBuilder.FreshMessageId(settings.FromAddress), time.GetUtcNow());
        return await SendAsync(reader, sender, metrics, time, new EffectiveSettings(settings, null), message, to, "smtp_test", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One test send of either test endpoint: open the password, send, answer the SMTP error or <c>200</c>.</summary>
    public static async Task<Results<Ok<TestEmailBody>, ProblemResult>> SendAsync(
        SmtpSettingsReader reader,
        SmtpSender sender,
        EmailMetrics metrics,
        TimeProvider time,
        EffectiveSettings settings,
        MimeKit.MimeMessage message,
        string to,
        string kind,
        CancellationToken cancellationToken)
    {
        var (problem, sentAt) = await DeliverAsync(reader, sender, metrics, time, settings, message, kind, redactFor: null, cancellationToken).ConfigureAwait(false);
        return problem is null ? TypedResults.Ok(new TestEmailBody(to, sentAt)) : problem;
    }

    /// <summary>
    /// Sends one test message now: the problem when it failed, else when it went out. With <paramref name="redactFor"/>,
    /// the SMTP text of a failure has that address replaced (spec 0067, AC-7: an agent learns no person's email).
    /// </summary>
    public static async Task<(ProblemResult? Problem, DateTimeOffset SentAt)> DeliverAsync(
        SmtpSettingsReader reader,
        SmtpSender sender,
        EmailMetrics metrics,
        TimeProvider time,
        EffectiveSettings settings,
        MimeKit.MimeMessage message,
        string kind,
        string? redactFor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(sender);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(time);
        var endpoint = await reader.OpenAsync(settings, cancellationToken).ConfigureAwait(false);
        if (endpoint is null)
        {
            return (EmailErrors.SendFailed.Problem(PasswordUnreadable, settings.Project is null
                ? "An admin saves the SMTP password again in Instance settings, Email."
                : "An admin saves the project's SMTP password again on the project's Email page, SMTP tab."), default);
        }

        var started = Stopwatch.GetTimestamp();
        var failure = await sender.SendAsync(endpoint, message, cancellationToken).ConfigureAwait(false);
        metrics.Sent(kind, failure is null ? "sent" : "failed", Stopwatch.GetElapsedTime(started));
        if (failure is null)
        {
            return (null, time.GetUtcNow());
        }

        var text = redactFor is null ? failure.Text : RecipientRedaction.Apply(failure.Text, redactFor);
        return (EmailErrors.SendFailed.Problem(text), default);
    }

    public static ProblemResult NotConfigured() =>
        EmailErrors.SmtpNotConfigured.Problem("No SMTP settings are saved on this instance.");

    private const string TestHtml = """
        <!DOCTYPE html>
        <html lang="en"><head><meta charset="utf-8"><title>Orvano test email</title></head>
        <body style="margin:0;padding:24px;font-family:-apple-system,Segoe UI,Helvetica,Arial,sans-serif;color:#111827;background:#ffffff">
        <p style="margin:0 0 12px;font-size:16px;line-height:24px">This is a test email from your Orvano instance.</p>
        <p style="margin:0;font-size:16px;line-height:24px">If you can read it, auth emails will reach your users.</p>
        </body></html>
        """;

    private static partial class Log
    {
        [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "SMTP settings saved: {Host}:{Port}")]
        public static partial void Saved(ILogger logger, string host, int port);

        [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "SMTP settings removed (they pointed at {Host})")]
        public static partial void Removed(ILogger logger, string host);
    }
}
