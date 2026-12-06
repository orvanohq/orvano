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

/// <summary>One auth email the project queued, and what became of it. Holds no link, code or body.</summary>
/// <param name="Id">The email's ID.</param>
/// <param name="Kind"><c>verification</c>, <c>magic_link</c>, <c>passcode</c> or <c>password_reset</c>.</param>
/// <param name="To">The recipient.</param>
/// <param name="UserId">The end user it was for, when the sender named one.</param>
/// <param name="Status"><c>queued</c> (waiting or retrying), <c>sent</c> (the SMTP server accepted it) or <c>failed</c> (no more tries).</param>
/// <param name="Attempts">How many SMTP sends were tried.</param>
/// <param name="Error">The last SMTP error, or <see langword="null"/>.</param>
/// <param name="CreatedAt">When it was queued.</param>
/// <param name="UpdatedAt">When its status last changed.</param>
/// <param name="SentAt">When the SMTP server accepted it, or <see langword="null"/>.</param>
internal sealed record EmailMessageBody(
    EmailId Id,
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
        new(row.Id, row.Kind, row.To, row.UserId, row.Status, row.Attempts, row.Error, row.CreatedAt, row.UpdatedAt, row.SentAt);
}

/// <summary>The project's auth email records (spec 0017, AC-15): <c>email_message.list</c>.</summary>
internal static class EmailMessageEndpoints
{
    public static void Map(RouteGroupBuilder messages)
    {
        messages.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("email_message.list")
            .WithSummary("List the project's auth emails, newest first, with their status and the last SMTP error. Records are kept 30 days.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound);
    }

    private static async Task<Results<Ok<Page<EmailMessageBody>>, ProblemResult>> ListAsync(
        PageRequest page,
        [FromQuery(Name = "status")] string? status,
        [FromQuery(Name = "kind")] string? kind,
        ITenantContext tenant,
        NpgsqlDataSource database,
        CancellationToken cancellationToken)
    {
        var errors = new List<FieldError>();
        if (status is not null && !EmailStatus.All.Contains(status))
        {
            errors.Add(new FieldError("query", "status", "invalid", "status is queued, sent or failed."));
        }

        if (kind is not null && !TemplateKinds.TryParse(kind, out _))
        {
            errors.Add(new FieldError("query", "kind", "invalid", "kind is verification, magic_link, passcode or password_reset."));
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
        var rows = await EmailMessageStore.ListAsync(connection, transaction, projectId, status, kind, before, page.Limit + 1, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage([.. rows.Select(EmailMessageBody.From)], m => [m.CreatedAt, m.Id.ToString()]));
    }
}
