using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Npgsql;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Modules.Email.Messages;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Email.AccountEmails;

/// <summary>One account email the instance queued, and what became of it. Holds no link, token or body.</summary>
/// <param name="Id">The email's ID.</param>
/// <param name="Kind"><c>invitation</c>, <c>password_reset</c> or <c>webhook_disabled</c>.</param>
/// <param name="To">The recipient.</param>
/// <param name="AccountId">The console account a password reset was for, or <see langword="null"/>.</param>
/// <param name="InvitationId">The invitation an invite email was for, or <see langword="null"/>.</param>
/// <param name="Status"><c>queued</c> (waiting or retrying), <c>sent</c> (the SMTP server accepted it) or <c>failed</c> (no more tries).</param>
/// <param name="Attempts">How many SMTP sends were tried.</param>
/// <param name="Error">The last SMTP error, or why it was not sent, or <see langword="null"/>.</param>
/// <param name="CreatedAt">When it was queued.</param>
/// <param name="UpdatedAt">When its status last changed.</param>
/// <param name="SentAt">When the SMTP server accepted it, or <see langword="null"/>.</param>
internal sealed record AccountEmailMessage(
    EmailId Id,
    string Kind,
    string To,
    AccountId? AccountId,
    InvitationId? InvitationId,
    string Status,
    int Attempts,
    string? Error,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? SentAt)
{
    public static AccountEmailMessage From(AccountMessageRow row) =>
        new(row.Id, row.Kind, row.To, row.AccountId, row.InvitationId, row.Status, row.Attempts, row.Error, row.CreatedAt, row.UpdatedAt, row.SentAt);
}

/// <summary>The instance's account email records (spec 0024, AC-8): <c>account_email.list</c>.</summary>
internal static class AccountMessageEndpoints
{
    public static void Map(RouteGroupBuilder accountMessages)
    {
        accountMessages.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Admin)
            .WithName("account_email.list")
            .WithSummary("List the instance's account emails (invite links and console password resets), newest first, with their status and the last error. Records are kept at least 31 days.");
    }

    private static async Task<Results<Ok<Page<AccountEmailMessage>>, ProblemResult>> ListAsync(
        PageRequest page,
        [FromQuery(Name = "status")] string? status,
        [FromQuery(Name = "kind")] string? kind,
        NpgsqlDataSource database,
        CancellationToken cancellationToken)
    {
        var errors = new List<FieldError>();
        if (status is not null && !EmailStatus.All.Contains(status))
        {
            errors.Add(new FieldError("query", "status", "invalid", "status is queued, sent or failed."));
        }

        if (kind is not null && !AccountEmailKinds.All.Contains(kind))
        {
            errors.Add(new FieldError("query", "kind", "invalid", "kind is invitation, password_reset or webhook_disabled."));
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

        var rows = await AccountMessageStore.ListAsync(database, status, kind, before, page.Limit + 1, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage([.. rows.Select(AccountEmailMessage.From)], m => [m.CreatedAt, m.Id.ToString()]));
    }
}
