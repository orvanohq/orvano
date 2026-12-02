using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Projects.Members;

/// <summary>A member of the organization, with who they are and when they were last active.</summary>
/// <param name="Id">The member.</param>
/// <param name="AccountId">The member's console account.</param>
/// <param name="Email">The account's email, or <see langword="null"/> while a removal is finishing.</param>
/// <param name="Name">The person's name, or <see langword="null"/> while a removal is finishing.</param>
/// <param name="Role"><c>admin</c>, <c>developer</c> or <c>viewer</c>.</param>
/// <param name="CreatedAt">When they joined.</param>
/// <param name="UpdatedAt">When their membership last changed.</param>
/// <param name="LastSeenAt">The newest use of any of their console sessions, or <see langword="null"/>.</param>
internal sealed record MemberBody(MemberId Id, AccountId AccountId, string? Email, string? Name, string Role, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? LastSeenAt);

/// <summary>
/// <c>GET /v1/members</c> (spec 0011, "List members"): every member, oldest first, for any member (viewer and up).
/// Reads a page of <c>projects.members</c>, then asks Auth once for that page's accounts.
/// </summary>
internal static class ListMembersEndpoint
{
    private const string Sql = """
        SELECT id, account_id, role, created_at, updated_at
        FROM projects.members
        WHERE ($1::timestamptz IS NULL OR (created_at, id) > ($1, $2))
        ORDER BY created_at, id
        LIMIT $3
        """;

    public static void Map(RouteGroupBuilder members)
    {
        members.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("member.list")
            .WithSummary("List the organization's members, oldest first, with their role and when they were last active.");
    }

    private static async Task<Ok<Page<MemberBody>>> ListAsync(PageRequest page, NpgsqlDataSource database, IAccountDirectory accounts, CancellationToken cancellationToken)
    {
        DateTimeOffset? afterTime = null;
        Guid afterId = Guid.Empty;
        if (page.AfterKeys(2) is { } keys)
        {
            if (keys[0].ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(keys[0].GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
                || keys[1].ValueKind != JsonValueKind.String
                || !MemberId.TryParse(keys[1].GetString(), null, out var id))
            {
                throw PageRequest.InvalidCursor();
            }

            afterTime = time;
            afterId = id.Value;
        }

        var rows = new List<(MemberId Id, AccountId AccountId, string Role, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)>();
        await using (var command = database.CreateCommand(Sql))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = (object?)afterTime ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            command.Parameters.Add(new NpgsqlParameter { Value = afterId, NpgsqlDbType = NpgsqlDbType.Uuid });
            command.Parameters.Add(new NpgsqlParameter { Value = page.Limit + 1, NpgsqlDbType = NpgsqlDbType.Integer });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add((MemberId.From(reader.GetGuid(0)), AccountId.From(reader.GetGuid(1)), reader.GetString(2),
                    reader.GetFieldValue<DateTimeOffset>(3), reader.GetFieldValue<DateTimeOffset>(4)));
            }
        }

        var people = await accounts.GetManyAsync([.. rows.Take(page.Limit).Select(r => r.AccountId)], cancellationToken).ConfigureAwait(false);
        var bodies = rows.Select(r =>
        {
            var person = people.GetValueOrDefault(r.AccountId);
            return new MemberBody(r.Id, r.AccountId, person?.Email, person?.Name, r.Role, r.CreatedAt, r.UpdatedAt, person?.LastSeenAt);
        }).ToList();
        return TypedResults.Ok(page.ToPage(bodies, m => [m.CreatedAt, m.Id.ToString()]));
    }
}
