using Npgsql;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The database keeps the label format the app keeps (spec 0027, AC-4), on a new server and on one that is upgraded.</summary>
public sealed class UserLabelsCheckTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Migration = "%_UserLabelsCheckEach";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_check_takes_what_the_app_takes_and_refuses_each_other_list()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var host = await new OrvanoAppFactory(owner).StartAsync(Cancel);

        foreach (var good in new string[][] { [], ["pro"], ["0", "a-b_c", new string('a', 36)], [.. Enumerable.Range(0, 20).Select(i => $"l{i}")] })
        {
            await InsertAsync(owner, good);
        }

        foreach (var bad in new string?[][] { [""], ["", "pro"], ["pro", ""], ["pro", "", "staff"], ["pro staff"], ["pro", "a b"], [" pro"], ["pro "], ["Pro"], ["-a"], ["a,b"], [null],
            [new string('a', 37)], [.. Enumerable.Range(0, 21).Select(i => $"l{i}")] })
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => InsertAsync(owner, bad));
            Assert.Equal((PostgresErrorCodes.CheckViolation, "ck_users_labels"), (refused.SqlState, refused.ConstraintName));
        }
    }

    [Fact]
    public async Task An_upgrade_takes_out_the_entries_the_old_check_let_in_and_keeps_every_label()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using (await new OrvanoAppFactory(owner).StartAsync(Cancel))
        {
        }

        // Back to the schema before the migration, with the rows its check took.
        await ExecuteAsync(owner, """
            ALTER TABLE auth.users DROP CONSTRAINT ck_users_labels;
            ALTER TABLE auth.users ADD CONSTRAINT ck_users_labels CHECK (cardinality(labels) <= 20 AND array_position(labels, NULL) IS NULL
              AND array_to_string(labels, ' ') ~ '^([a-z0-9][a-z0-9_-]{0,35}( |$))*$');
            """, Cancel);
        await ExecuteAsync(owner, $"DELETE FROM auth.__ef_migrations_history WHERE migration_id LIKE '{Migration}'", Cancel);
        var rows = new (Guid Id, string[] Before, string[] After)[]
        {
            (Guid.CreateVersion7(), ["pro", ""], ["pro"]),
            (Guid.CreateVersion7(), [""], []),
            (Guid.CreateVersion7(), ["a b", "staff"], ["staff"]),
            (Guid.CreateVersion7(), ["pro", "staff"], ["pro", "staff"]),
            (Guid.CreateVersion7(), [], []),
        };
        foreach (var (id, before, _) in rows)
        {
            await InsertAsync(owner, before, id);
        }

        await using var upgraded = await new OrvanoAppFactory(owner).StartAsync(Cancel);

        Assert.Equal(1L, await ScalarAsync<long>(owner, $"SELECT count(*) FROM auth.__ef_migrations_history WHERE migration_id LIKE '{Migration}'", Cancel));
        foreach (var (id, _, after) in rows)
        {
            Assert.Equal(after, await ScalarAsync<string[]>(owner, "SELECT labels FROM auth.users WHERE id = $1", Cancel, id));
        }

        // The new check is a full one, so a dump carries it inside CREATE TABLE and a restore checks every row.
        Assert.True(await ScalarAsync<bool>(owner, "SELECT convalidated FROM pg_constraint WHERE conname = 'ck_users_labels'", Cancel));
        await Assert.ThrowsAsync<PostgresException>(() => InsertAsync(owner, [""]));
    }

    private static Task InsertAsync(string owner, string?[] labels, Guid? id = null) =>
        ExecuteAsync(owner, "INSERT INTO auth.users (id, project_id, labels, created_at, updated_at) VALUES ($1, $2, $3, now(), now())", Cancel,
            id ?? Guid.CreateVersion7(), Guid.CreateVersion7(), labels);
}
