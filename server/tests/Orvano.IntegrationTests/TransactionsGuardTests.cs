using System.Net;
using Microsoft.Extensions.Logging;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.RowsTestSupport;
using static Orvano.IntegrationTests.TransactionsTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0038: the filter guard as a compare and set (AC-7), and the bounds of a run: lock waits, deadlocks and the time limit (AC-8).</summary>
public sealed class TransactionsGuardTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static async Task<string> ProductAsync(HttpClient client, string key, string project, string sku, int stock) =>
        (await client.InsertAsync(key, project, "products", new { sku, stock })).GetProperty("id").GetString()!;

    // covers: AC-7
    [Fact]
    public async Task A_guard_changes_a_matching_row_and_a_stale_one_rolls_everything_back()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Shop);
        var lamp = await ProductAsync(client, key, project, "lamp", 5);
        var desk = await ProductAsync(client, key, project, "desk", 1);

        var results = await client.RunTxAsync(key, project,
            new { op = "update", table = "products", row_id = lamp, data = new { stock = 4 }, filter = "stock.eq.5,sku.eq.lamp" },
            new { op = "delete", table = "products", row_id = desk, filter = "stock.gte.1" });
        Assert.Equal(4, results[0].GetProperty("row").GetProperty("stock").GetInt32());

        var stale = await client.TxProblemAsync(key, project, HttpStatusCode.Conflict, "db.condition_failed",
            new { op = "create", table = "orders", data = new { total = 1 } },
            new { op = "update", table = "products", row_id = lamp, data = new { stock = 3 }, filter = "stock.eq.5" });
        Assert.Equal("Step 1 (update products): The row of products no longer matches the step's filter, so nothing changed.", stale.GetProperty("detail").GetString());
        Assert.Equal(["body steps[1] step_failed"], Errors(stale));
        Assert.Equal("Read the row again, then send the transaction with the values you read in filter.", stale.GetProperty("hint").GetString());
        await client.TxProblemAsync(key, project, HttpStatusCode.Conflict, "db.condition_failed",
            new { op = "delete", table = "products", row_id = lamp, filter = "stock.eq.5" });
        await client.TxProblemAsync(key, project, HttpStatusCode.NotFound, "db.row_not_found",
            new { op = "delete", table = "products", row_id = desk, filter = "stock.eq.1" });

        Assert.Empty(await client.ListAsync(key, project, "orders"));
        Assert.Equal(4, Assert.Single(await client.ListAsync(key, project, "products")).GetProperty("stock").GetInt32());
        Assert.Equal(["db.row.updated api_key default.products", "db.row.deleted api_key default.products"], (await OutboxAsync(owner, project)).Skip(2));
    }

    // covers: AC-7
    [Fact]
    public async Task Two_guarded_decrements_of_one_row_commit_exactly_once()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Shop);
        var lamp = await ProductAsync(client, key, project, "lamp", 5);

        Task<HttpResponseMessage> Decrement() => client.SendAsync(Tx(key, project, new
        {
            steps = new[] { new { op = "update", table = "products", row_id = lamp, data = new { stock = 4 }, filter = "stock.eq.5" } },
        }), Cancel);

        Task<HttpResponseMessage> first, second;
        await using (await LockRowAsync(host, project, "products", lamp))
        {
            first = Decrement();
            second = Decrement();
            await WaitForLockWaitersAsync(owner, 2);
        }

        var answers = await Task.WhenAll(first, second);
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], answers.Select(a => a.StatusCode).Order());
        await ProblemAsync(answers.Single(a => a.StatusCode == HttpStatusCode.Conflict), HttpStatusCode.Conflict, "db.condition_failed");
        Assert.Equal(4, Assert.Single(await client.ListAsync(key, project, "products")).GetProperty("stock").GetInt32());
    }

    // covers: AC-7
    [Fact]
    public async Task Under_rules_a_failed_guard_tells_missing_from_forbidden_from_stale()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin,
        [
            .. Table("notes", ("title", "text")), SetRules("notes", read: ["any"], create: ["any"], update: ["owner"], delete: ["owner"]),
            .. Table("open", ("title", "text")), SetRules("open", read: ["any"], create: ["any"], update: ["any"], delete: ["any"]),
        ]);
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var owned = (await client.InsertAsync(user.AccessToken, project, "notes", new { title = "mine" })).GetProperty("id").GetString()!;
        var open = (await client.InsertAsync(key, project, "open", new { title = "x" })).GetProperty("id").GetString()!;
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write"]);

        // An agent has no app user, so an owner rule never lets it change a row: refused before any statement runs.
        foreach (var op in new[] { "update", "delete" })
        {
            object Step(string table, string id) => op == "update"
                ? new { op, table, row_id = id, data = new { title = "y" }, filter = "title.eq.z" }
                : new { op, table, row_id = id, filter = "title.eq.z" };

            await client.TxProblemAsync(agent, project, HttpStatusCode.Forbidden, "db.permission_denied", Step("notes", owned));
            await client.TxProblemAsync(agent, project, HttpStatusCode.NotFound, "db.row_not_found", Step("open", "0190a2b3-c4d5-7e6f-8a9b-0c1d2e3f4a5b"));
            await client.TxProblemAsync(agent, project, HttpStatusCode.Conflict, "db.condition_failed", Step("open", open));
        }

        Assert.Equal("mine", Assert.Single(await client.ListAsync(key, project, "notes")).GetProperty("title").GetString());
    }

    // covers: AC-8
    [Fact]
    public async Task A_lock_held_past_the_lock_timeout_answers_row_locked_for_the_step()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel, new Dictionary<string, string> { ["Database:Tenant:LockTimeout"] = "00:00:01" });
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Shop);
        var lamp = await ProductAsync(client, key, project, "lamp", 5);

        await using (await LockRowAsync(host, project, "products", lamp))
        {
            var locked = await client.TxProblemAsync(key, project, HttpStatusCode.Conflict, "db.row_locked",
                new { op = "create", table = "orders", data = new { total = 1 } },
                new { op = "update", table = "products", row_id = lamp, data = new { stock = 4 } });
            Assert.Equal(["body steps[1] step_failed"], Errors(locked));
        }

        Assert.Empty(await client.ListAsync(key, project, "orders"));
        Assert.Single(await OutboxAsync(owner, project));
    }

    // covers: AC-8
    [Fact]
    public async Task Two_transactions_locking_rows_in_opposite_order_deadlock_once()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Shop);
        var a = await ProductAsync(client, key, project, "a", 1);
        var b = await ProductAsync(client, key, project, "b", 1);
        var c = await ProductAsync(client, key, project, "c", 1);

        Task<HttpResponseMessage> Run(params string[] ids) => client.SendAsync(Tx(key, project, new
        {
            steps = ids.Select(id => new { op = "update", table = "products", row_id = id, data = new { stock = 2 } }).ToArray(),
        }), Cancel);

        // Both take their first row, then queue on c; when c frees, each wants the other's first row.
        Task<HttpResponseMessage> one, two;
        await using (await LockRowAsync(host, project, "products", c))
        {
            one = Run(a, c, b);
            two = Run(b, c, a);
            await WaitForLockWaitersAsync(owner, 2);
        }

        var answers = await Task.WhenAll(one, two);
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], answers.Select(r => r.StatusCode).Order());
        await ProblemAsync(answers.Single(r => r.StatusCode == HttpStatusCode.Conflict), HttpStatusCode.Conflict, "db.row_locked");
    }

    // covers: AC-8
    [Fact]
    public async Task A_run_past_its_time_limit_answers_503_rolls_back_and_leaves_the_pool_clean()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel, new Dictionary<string, string> { ["Database:Transactions:Timeout"] = "00:00:01" });
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, [.. Shop, .. Table("notes", ("title", "text")), SetRules("notes", read: ["users"], create: ["any"])]);
        var lamp = await ProductAsync(client, key, project, "lamp", 5);
        await client.InsertAsync(key, project, "notes", new { title = "for users" });

        await using (await LockRowAsync(host, project, "products", lamp))
        {
            var late = await client.TxProblemAsync(key, project, HttpStatusCode.ServiceUnavailable, "db.query_timeout",
                new { op = "create", table = "orders", data = new { total = 1 } },
                new { op = "update", table = "products", row_id = lamp, data = new { stock = 4 } });
            Assert.Equal("The transaction passed its time limit of 1 second, so nothing changed.", late.GetProperty("detail").GetString());
        }

        var logged = Assert.Single(host.Logs.Entries, e => e.Message.StartsWith("A server transaction passed its time limit", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, logged.Level);
        Assert.Equal($"A server transaction passed its time limit: project {project}, 2 steps, failing step 1", logged.Message);

        Assert.Empty(await client.ListAsync(key, project, "orders"));
        Assert.Equal(2, (await OutboxAsync(owner, project)).Count);

        // The pool's connections carry no claims or role from the cancelled run: a guest still sees nothing under rules.
        for (var i = 0; i < 5; i++)
        {
            Assert.Empty(await client.ListAsync(null, project, "notes"));
            await client.RunTxAsync(key, project, new { op = "update", table = "products", row_id = lamp, data = new { stock = 5 - i } });
        }
    }

    // covers: AC-4, AC-8
    [Fact]
    public async Task A_request_the_caller_aborts_commits_nothing_and_leaves_the_pool_clean()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, [.. Shop, .. Table("notes", ("title", "text")), SetRules("notes", read: ["users"], create: ["any"])]);
        var lamp = await ProductAsync(client, key, project, "lamp", 5);
        await client.InsertAsync(key, project, "notes", new { title = "for users" });

        await using (await LockRowAsync(host, project, "products", lamp))
        {
            using var abort = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
            // An aborted request has no answer in the contract: the pipeline logs it as 499 (client closed request).
            var sent = client.SendAsync(ContractCheck.Skip(Tx(key, project, new
            {
                steps = new object[]
                {
                    new { op = "create", table = "orders", data = new { total = 1 } },
                    new { op = "update", table = "products", row_id = lamp, data = new { stock = 4 } },
                },
            })), abort.Token);
            await WaitForLockWaitersAsync(owner, 1);
            await abort.CancelAsync();
            try
            {
                using var answer = await sent;
                Assert.Equal(499, (int)answer.StatusCode);
            }
            catch (OperationCanceledException)
            {
                // The client gave up before any answer: just as good.
            }
        }

        // The aborted run rolled back: its order never lands, even well after the lock is gone (a run that missed the
        // abort would have committed by now).
        await Task.Delay(TimeSpan.FromSeconds(1), Cancel);
        Assert.Empty(await client.ListAsync(key, project, "orders"));
        Assert.Equal(5, Assert.Single(await client.ListAsync(key, project, "products")).GetProperty("stock").GetInt32());
        Assert.Equal(2, (await OutboxAsync(owner, project)).Count);
        for (var i = 0; i < 5; i++)
        {
            Assert.Empty(await client.ListAsync(null, project, "notes"));
            await client.RunTxAsync(key, project, new { op = "update", table = "products", row_id = lamp, data = new { stock = 5 - i } });
        }
    }

    // covers: AC-8
    [Fact]
    public async Task A_time_limit_out_of_range_stops_startup_naming_the_setting()
    {
        foreach (var value in new[] { "00:00:00.500", "00:02:01" })
        {
            await using var host = new OrvanoAppFactory(await postgres.CreateDatabaseAsync(), settings: new Dictionary<string, string> { ["Database:Transactions:Timeout"] = value });
            var failure = host.StartupValidationFailure();
            Assert.NotNull(failure);
            Assert.Contains("Database:Transactions:Timeout", failure.Message, StringComparison.Ordinal);
        }
    }
}
