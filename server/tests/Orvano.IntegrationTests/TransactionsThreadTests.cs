using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.RowsTestSupport;
using static Orvano.IntegrationTests.TransactionsTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The thread of spec 0038: a key creates an order and its items through a ref in one transaction, and a failing last step rolls every step back.</summary>
public sealed class TransactionsThreadTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_key_creates_an_order_and_its_items_in_one_transaction()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Shop);

        var response = await client.SendAsync(Tx(key, project, new
        {
            steps = new object[]
            {
                new { op = "create", table = "orders", @ref = "order", data = new { total = 30 } },
                new { op = "create", table = "order_items", data = new Dictionary<string, object> { ["order_id"] = Ref("order"), ["sku"] = "a" }, select = "id,order_id,sku" },
                new { op = "create", table = "order_items", data = new Dictionary<string, object> { ["order_id"] = Ref("order"), ["sku"] = "b" } },
            },
        }), Cancel);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var results = (await AuthTestSupport.JsonAsync(response, HttpStatusCode.OK, Cancel)).GetProperty("results").EnumerateArray().ToList();

        Assert.Equal(3, results.Count);
        Assert.All(results, r => Assert.Equal("create", r.GetProperty("op").GetString()));
        Assert.All(results, r => Assert.Equal(JsonValueKind.Null, r.GetProperty("rows").ValueKind));
        var order = results[0].GetProperty("row");
        var orderId = order.GetProperty("id").GetString()!;
        Assert.Equal(30, order.GetProperty("total").GetInt32());
        var first = results[1].GetProperty("row");
        Assert.Equal(["id", "order_id", "sku"], first.EnumerateObject().Select(p => p.Name));
        Assert.Equal(orderId, first.GetProperty("order_id").GetString());
        Assert.Equal(orderId, results[2].GetProperty("row").GetProperty("order_id").GetString());

        // IDs ascend in step order, and every row shares the transaction's time.
        var ids = results.Select(r => r.GetProperty("row").GetProperty("id").GetString()!).ToList();
        Assert.Equal(ids.Order(StringComparer.Ordinal), ids);
        Assert.Equal(order.GetProperty("created_at").GetString(), results[2].GetProperty("row").GetProperty("created_at").GetString());

        Assert.Equal(["db.row.created api_key default.orders", "db.row.created api_key default.order_items", "db.row.created api_key default.order_items"], await OutboxAsync(owner, project));
        Assert.Equal(["db.row.created api_key row", "db.row.created api_key row", "db.row.created api_key row"], await AuditAsync(owner, project));
    }

    [Fact]
    public async Task A_failing_last_step_rolls_back_every_step()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Shop);
        await client.RunTxAsync(key, project, new { op = "create", table = "order_items", data = new { sku = "taken" } });

        var problem = await client.TxProblemAsync(key, project, HttpStatusCode.Conflict, "db.unique_violation",
            new { op = "create", table = "orders", @ref = "order", data = new { total = 1 } },
            new { op = "create", table = "order_items", data = new Dictionary<string, object> { ["order_id"] = Ref("order"), ["sku"] = "fresh" } },
            new { op = "create", table = "order_items", data = new { sku = "taken" } });

        Assert.StartsWith("Step 2 (create order_items): ", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(["body steps[2] step_failed"], Errors(problem));
        Assert.Empty(await client.ListAsync(key, project, "orders"));
        Assert.Single(await client.ListAsync(key, project, "order_items"));
        Assert.Equal(["db.row.created api_key default.order_items"], await OutboxAsync(owner, project));
        Assert.Equal(["db.row.created api_key row"], await AuditAsync(owner, project));
    }

    // covers: AC-10
    [Fact]
    public async Task A_delete_that_cascades_writes_events_only_for_the_rows_steps_name()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Shop);

        // The items made in this very transaction go with their order by cascade, and only the steps' own rows get events.
        await client.RunTxAsync(key, project,
            new { op = "create", table = "orders", @ref = "order", data = new { total = 1 } },
            new { op = "create_many", table = "order_items", rows = new[] { new Dictionary<string, object> { ["order_id"] = Ref("order"), ["sku"] = "a" }, new Dictionary<string, object> { ["order_id"] = Ref("order"), ["sku"] = "b" } } },
            new { op = "delete", table = "orders", row_ref = "order" });

        Assert.Empty(await client.ListAsync(key, project, "orders"));
        Assert.Empty(await client.ListAsync(key, project, "order_items"));
        Assert.Equal(["db.row.created api_key default.orders", "db.row.created api_key default.order_items", "db.row.created api_key default.order_items", "db.row.deleted api_key default.orders"],
            await OutboxAsync(owner, project));
        Assert.Equal(4, (await AuditAsync(owner, project)).Count);
    }

    // covers: AC-14
    [Fact]
    public async Task Each_transaction_is_measured_once_by_access_and_outcome()
    {
        var measured = new ConcurrentBag<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name.StartsWith("orvano.db.", StringComparison.Ordinal))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => measured.Add(instrument.Name == "orvano.db.transactions.steps"
            ? $"{instrument.Name} {value}"
            : instrument.Name + string.Concat(tags.ToArray().OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => $" {t.Key}={t.Value}"))));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            measured.Add(instrument.Name + (value >= 0 ? string.Concat(tags.ToArray().OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => $" {t.Key}={t.Value}")) : " negative")));
        listener.Start();

        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Shop);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write"]);

        var marker = Guid.NewGuid().ToString("N")[..8];
        await client.RunTxAsync(key, project,
            new { op = "create", table = "orders", data = new { total = 1 } },
            new { op = "create_many", table = "order_items", rows = new[] { new { sku = marker + "a" }, new { sku = marker + "b" } } },
            new { op = "create", table = "orders", data = new { total = 2 } });
        await client.TxProblemAsync(key, project, HttpStatusCode.BadRequest, "request.validation_failed", new { op = "upsert", table = "orders" });
        await client.TxProblemAsync(agent, project, HttpStatusCode.NotFound, "db.table_not_found", new { op = "delete", table = "orders", row_id = "0190a2b3-c4d5-7e6f-8a9b-0c1d2e3f4a5b" });

        Assert.Contains("orvano.db.transactions.requests access=bypass outcome=ok", measured);
        Assert.Contains("orvano.db.transactions.duration access=bypass outcome=ok", measured);
        Assert.Contains("orvano.db.transactions.steps 3", measured);
        Assert.Contains("orvano.db.transactions.requests access=bypass outcome=invalid", measured);
        Assert.Contains("orvano.db.transactions.requests access=rules outcome=not_found", measured);
        Assert.DoesNotContain("orvano.db.transactions.duration negative", measured);
    }
}
