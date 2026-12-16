using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Permissions;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// The evaluator and the compiled policies agree (spec 0030, AC-12): random rules, five callers and rows with and without
/// an owner, every action, through Postgres under the project's <c>api</c> role and through <see cref="PermissionRules"/>.
/// </summary>
public sealed class PermissionEquivalenceTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const int RuleSets = 30;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-12
    [Fact]
    public async Task The_evaluator_answers_every_generated_case_as_postgres_does()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Equivalence", Cancel);
        await client.MigrateAsync(admin, project, CreateTable("eq"), AddColumn("eq", "title", "text"));

        UserId[] users = [UserId.New(), UserId.New(), UserId.New()];
        PermissionCaller[] callers =
        [
            new(CallerKind.Guest, null, [], false),
            new(CallerKind.Agent, null, [], false),
            new(CallerKind.User, users[0].Value, [], false),
            new(CallerKind.User, users[1].Value, ["pro"], false),
            new(CallerKind.User, users[2].Value, ["pro", "vip"], false),
        ];
        Guid?[] owners = [null, users[0].Value, users[1].Value];
        var rows = owners.Select(_ => Guid.CreateVersion7()).ToArray();
        for (var i = 0; i < rows.Length; i++)
        {
            await AsRoleAsync(host, project, "owner", "INSERT INTO eq (id, owner_id, title) VALUES ($1, $2, 'row')", rows[i], owners[i]);
        }

        string[] pool = ["any", "guests", "users", "owner", $"user:{users[0]}", $"user:{users[2]}", "label:pro", "label:vip", "label:none"];
        var random = new Random(30);
        var database = TenancyTestHelpers.TenantDatabaseOf(host.Services);
        var projectId = ProjectId.Parse(project, null);
        var mismatches = new List<string>();
        var cases = 0;
        var allowed = 0;
        var current = PermissionRules.Empty;

        for (var set = 0; set < RuleSets; set++)
        {
            var rules = Generate(random, pool);
            if (Same(rules, current))
            {
                continue;
            }

            await client.MigrateAsync(admin, project, SetRules("eq", Texts(rules.Read), Texts(rules.Create), Texts(rules.Update), Texts(rules.Delete)));
            current = rules;
            var label = $"rules {string.Join(" | ", Texts(rules.Read))} / {string.Join(" | ", Texts(rules.Create))} / {string.Join(" | ", Texts(rules.Update))} / {string.Join(" | ", Texts(rules.Delete))}";

            foreach (var caller in callers)
            {
                var claims = CallerClaims.Of(caller);
                for (var r = 0; r < rows.Length; r++)
                {
                    Check(mismatches, ref cases, ref allowed, $"{label}: {caller.KindName} {caller.UserId} reads row of {owners[r]}",
                        rules.CanRead(caller, owners[r]), await AffectsAsync(database, projectId, claims, "SELECT 1 FROM eq WHERE id = $1", rows[r]));
                    Check(mismatches, ref cases, ref allowed, $"{label}: {caller.KindName} {caller.UserId} deletes row of {owners[r]}",
                        rules.CanDelete(caller, owners[r]), await AffectsAsync(database, projectId, claims, "DELETE FROM eq WHERE id = $1", rows[r]));
                    Check(mismatches, ref cases, ref allowed, $"{label}: {caller.KindName} {caller.UserId} creates a row of {owners[r]}",
                        rules.CanCreate(caller, owners[r]), await AffectsAsync(database, projectId, claims, "INSERT INTO eq (owner_id, title) VALUES ($2, 'new')", Guid.Empty, owners[r]));

                    foreach (var newOwner in owners)
                    {
                        Check(mismatches, ref cases, ref allowed, $"{label}: {caller.KindName} {caller.UserId} updates row of {owners[r]} to {newOwner}",
                            rules.CanUpdate(caller, owners[r], newOwner),
                            await AffectsAsync(database, projectId, claims, "UPDATE eq SET owner_id = $2, title = 'changed' WHERE id = $1", rows[r], newOwner));
                    }
                }
            }
        }

        Assert.True(cases >= 2_000, $"Only {cases} cases ran; the spec asks for at least 2,000.");
        Assert.True(allowed > cases / 10 && allowed < cases * 9 / 10, $"{allowed} of {cases} cases were allowed; the generator should mix both answers.");
        Assert.True(mismatches.Count == 0, $"{mismatches.Count} of {cases} cases disagree:{Environment.NewLine}{string.Join(Environment.NewLine, mismatches.Take(20))}");
    }

    private static void Check(List<string> mismatches, ref int cases, ref int allowed, string description, bool evaluator, bool postgres)
    {
        cases++;
        allowed += postgres ? 1 : 0;
        if (evaluator != postgres)
        {
            mismatches.Add($"{description}: evaluator {evaluator}, postgres {postgres}");
        }
    }

    /// <summary>
    /// Runs one statement under rules with the caller's claims and rolls back: true when it touched a row, false when the
    /// policies filtered every row out or refused it (42501).
    /// </summary>
    private static async Task<bool> AffectsAsync(ITenantDatabase database, ProjectId project, string claims, string sql, Guid id, Guid? owner = null)
    {
        await using var transaction = await database.BeginAsync(project, DatabaseId.DefaultOf(project), TenantAccess.Rules, claims, Cancel);
        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction.Transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = id, NpgsqlDbType = NpgsqlDbType.Uuid });
        if (sql.Contains("$2", StringComparison.Ordinal))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = (object?)owner ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        }

        try
        {
            if (sql.StartsWith("SELECT", StringComparison.Ordinal))
            {
                return await command.ExecuteScalarAsync(Cancel) is not null;
            }

            return await command.ExecuteNonQueryAsync(Cancel) > 0;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            return false;
        }
        finally
        {
            await transaction.RollbackAsync(Cancel);
        }
    }

    private static PermissionRules Generate(Random random, string[] pool)
    {
        List<string> Pick() => [.. pool.OrderBy(_ => random.Next()).Take(random.Next(0, 4))];
        var read = Pick();
        var update = Pick();
        var delete = Pick();
        if (read.Count == 0 && (update.Count > 0 || delete.Count > 0))
        {
            read = [pool[random.Next(pool.Length)]];
        }

        return PermissionRules.Parse(read, Pick(), update, delete);
    }

    private static bool Same(PermissionRules a, PermissionRules b) =>
        a.Read.SequenceEqual(b.Read) && a.Create.SequenceEqual(b.Create) && a.Update.SequenceEqual(b.Update) && a.Delete.SequenceEqual(b.Delete);

    private static string[] Texts(IReadOnlyList<Principal> principals) => [.. principals.Select(p => p.ToString())];
}
