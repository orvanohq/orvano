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

        Assert.Equal(["db.row.created api_key orders", "db.row.created api_key order_items", "db.row.created api_key order_items"], await OutboxAsync(owner, project));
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
        Assert.Equal(["db.row.created api_key order_items"], await OutboxAsync(owner, project));
        Assert.Equal(["db.row.created api_key row"], await AuditAsync(owner, project));
    }
}
