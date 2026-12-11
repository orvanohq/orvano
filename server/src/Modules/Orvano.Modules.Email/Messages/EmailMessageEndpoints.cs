using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Modules.Email.Persistence;
using Orvano.Modules.Email.Templates;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Email.Messages;

/// <summary>One email the project queued, and what became of it. Holds no link, code or body.</summary>
/// <param name="Id">The email's ID.</param>
/// <param name="SendId">The send it belongs to, for an email the app sent (kind <c>send</c>), else <see langword="null"/>.</param>
/// <param name="Kind"><c>verification</c>, <c>magic_link</c>, <c>passcode</c> or <c>password_reset</c> for an auth email, <c>send</c> for an email the app sent.</param>
/// <param name="To">The recipient.</param>
/// <param name="UserId">The end user it was for, when the sender named one.</param>
/// <param name="Status"><c>queued</c> (waiting or retrying), <c>sent</c> (the SMTP server accepted it), <c>failed</c> (no more tries) or <c>skipped</c> (not sent: the user left the topic, or it was deleted).</param>
/// <param name="Attempts">How many SMTP sends were tried.</param>
/// <param name="Error">The last SMTP error, or <see langword="null"/>.</param>
/// <param name="CreatedAt">When it was queued.</param>
/// <param name="UpdatedAt">When its status last changed.</param>
/// <param name="SentAt">When the SMTP server accepted it, or <see langword="null"/>.</param>
internal sealed record EmailMessageBody(
    EmailId Id,
    EmailSendId? SendId,
    string Kind,
    string To,
    UserId? UserId,
    string Status,
    int Attempts,
    string? Error,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? SentAt)
{
    public static EmailMessageBody From(EmailMessageRow row) =>
        new(row.Id, row.SendId, row.Kind, row.To, row.UserId, row.Status, row.Attempts, row.Error, row.CreatedAt, row.UpdatedAt, row.SentAt);
}

/// <summary>The project's email records (spec 0017, AC-15; spec 0054 adds sends): <c>email_message.list</c>.</summary>
internal static class EmailMessageEndpoints
{
    public static void Map(RouteGroupBuilder messages)
    {
        messages.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("email_message.list")
            .WithSummary("List the project's emails, newest first, with their status and the last SMTP error. Filter by status, source (auth or send), send or user. Records are kept 30 days.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound);
    }

    private static async Task<Results<Ok<Page<EmailMessageBody>>, ProblemResult>> ListAsync(
        PageRequest page,
        [FromQuery(Name = "status")] string? status,
        [FromQuery(Name = "kind")] string? kind,
        [System.ComponentModel.Description("Only the emails of this send (snd_).")]
        [FromQuery(Name = "send_id")] string? sendId,
        [System.ComponentModel.Description("auth for auth emails, send for emails the app sent.")]
        [FromQuery(Name = "source")] string? source,
        [System.ComponentModel.Description("Only the emails to this end user (usr_).")]
        [FromQuery(Name = "user_id")] string? userId,
        ITenantContext tenant,
        NpgsqlDataSource database,
        CancellationToken cancellationToken)
    {
        var errors = new List<FieldError>();
        if (status is not null && !EmailStatus.All.Contains(status))
        {
            errors.Add(new FieldError("query", "status", "invalid", "status is queued, sent, failed or skipped."));
        }

        if (kind is not null && kind != "send" && !TemplateKinds.TryParse(kind, out _))
        {
            errors.Add(new FieldError("query", "kind", "invalid", "kind is verification, magic_link, passcode, password_reset or send."));
        }

        EmailSendId? send = null;
        if (sendId is not null)
        {
            if (EmailSendId.TryParse(sendId, null, out var parsed))
            {
                send = parsed;
            }
            else
            {
                errors.Add(new FieldError("query", "send_id", "invalid_format", "send_id is a send's ID, snd_ and 26 characters."));
            }
        }

        UserId? user = null;
        if (userId is not null)
        {
            if (UserId.TryParse(userId, null, out var parsedUser))
            {
                user = parsedUser;
            }
            else
            {
                errors.Add(new FieldError("query", "user_id", "invalid_format", "user_id is a user's ID, usr_ and 26 characters."));
            }
        }

        if (source is not null and not ("auth" or "send"))
        {
            errors.Add(new FieldError("query", "source", "invalid", "source is auth or send."));
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        (DateTimeOffset, Guid)? before = null;
        if (page.AfterKeys(2) is { } keys)
        {
            if (keys[0].ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(keys[0].GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                || keys[1].ValueKind != JsonValueKind.String
                || !EmailId.TryParse(keys[1].GetString(), null, out var id))
            {
                throw PageRequest.InvalidCursor();
            }

            before = (at, id.Value);
        }

        var projectId = tenant.ProjectId ?? throw new InvalidOperationException("RequiresProject sets the project before the handler runs.");
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var rows = await EmailMessageStore.ListAsync(connection, transaction, projectId, status, kind, before, page.Limit + 1, cancellationToken, send, source, user)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage([.. rows.Select(EmailMessageBody.From)], m => [m.CreatedAt, m.Id.ToString()]));
    }
}
