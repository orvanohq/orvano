using System.Net;
using System.Text;
using System.Text.Json;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.RowsTestSupport;
using static Orvano.IntegrationTests.TransactionsTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0038: every op and its result (AC-2, AC-3), the order of checks (AC-5), step naming (AC-4), refs (AC-6) and limits (AC-9).</summary>
public sealed class TransactionsStepsTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Missing = "0190a2b3-c4d5-7e6f-8a9b-0c1d2e3f4a5b";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly object[] Schema =
    [
        .. Shop,
        CreateTable("docs"), AddColumn("docs", "meta", "json"), AddColumn("docs", "order_id", "relation", references: "orders"),
        CreateTable("nodes"), AddColumn("nodes", "name", "text"), AddColumn("nodes", "parent_id", "relation", references: "nodes"),
    ];

    private async Task<(OrvanoAppFactory Host, HttpClient Client, string Owner, string Project, string Key)> StartAsync()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Schema);
        return (host, client, owner, project, key);
    }

    private static async Task<JsonElement> RawProblemAsync(HttpClient client, string key, string project, string body, HttpStatusCode status, string code) =>
        await ProblemAsync(await client.SendAsync(ContractCheck.Skip(RawTx(key, project, body)), Cancel), status, code);

    // covers: AC-2, AC-3
    [Fact]
    public async Task Every_op_answers_its_result()
    {
        var (host, client, owner, project, key) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var existing = (await client.InsertAsync(key, project, "products", new { sku = "p1", stock = 5 })).GetProperty("id").GetString()!;
        var gone = (await client.InsertAsync(key, project, "products", new { sku = "p2", stock = 1 })).GetProperty("id").GetString()!;

        var results = await client.RunTxAsync(key, project,
            new { op = "create", table = "orders", @ref = "o", data = new { total = 1 }, select = "total" },
            new { op = "create_many", table = "order_items", rows = new[] { new { sku = "a" }, new { sku = "b" } }, select = "sku" },
            new { op = "update", table = "orders", row_ref = "o", data = new { total = 9 }, select = "id,total" },
            new { op = "update", table = "products", row_id = existing, data = new { stock = 4 } },
            new { op = "delete", table = "products", row_id = gone },
            new { op = "create", table = "nodes", @ref = "n", data = new { name = "x" } },
            new { op = "delete", table = "nodes", row_ref = "n" });

        Assert.Equal(["create", "create_many", "update", "update", "delete", "create", "delete"], results.Select(r => r.GetProperty("op").GetString()));
        Assert.Equal("""{"total":1}""", results[0].GetProperty("row").GetRawText());
        Assert.Equal(JsonValueKind.Null, results[1].GetProperty("row").ValueKind);
        Assert.Equal(["""{"sku":"a"}""", """{"sku":"b"}"""], results[1].GetProperty("rows").EnumerateArray().Select(r => r.GetRawText()));
        Assert.Equal(9, results[2].GetProperty("row").GetProperty("total").GetInt32());
        Assert.Equal(4, results[3].GetProperty("row").GetProperty("stock").GetInt32());
        Assert.Equal($$"""{"id":"{{gone}}"}""", results[4].GetProperty("row").GetRawText());
        Assert.Equal(results[5].GetProperty("row").GetProperty("id").GetString(), results[6].GetProperty("row").GetProperty("id").GetString());

        // The update of a row created in the same transaction keeps one time for both stamps.
        var order = Assert.Single(await client.ListAsync(key, project, "orders"));
        Assert.Equal(order.GetProperty("created_at").GetString(), order.GetProperty("updated_at").GetString());
        Assert.Equal(results[2].GetProperty("row").GetProperty("id").GetString(), order.GetProperty("id").GetString());
        Assert.Equal(["p1"], (await client.ListAsync(key, project, "products")).Select(p => p.GetProperty("sku").GetString()));
        Assert.Equal(
            ["db.row.created api_key default.orders", "db.row.created api_key default.order_items", "db.row.created api_key default.order_items", "db.row.updated api_key default.orders",
                "db.row.updated api_key default.products", "db.row.deleted api_key default.products", "db.row.created api_key default.nodes", "db.row.deleted api_key default.nodes"],
            (await OutboxAsync(owner, project)).Skip(2));
    }

    // covers: AC-5
    [Fact]
    public async Task The_body_is_checked_in_a_fixed_order_of_kinds_before_any_row_changes()
    {
        var (host, client, owner, project, key) = await StartAsync();
        await using var _h = host;
        using var _c = client;

        // 1. Query, then JSON.
        var query = await ProblemAsync(await client.SendAsync(ContractCheck.Skip(Tx(key, project, new { steps = "x" }, "?select=id")), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal(["query select unknown_field"], Errors(query));
        await RawProblemAsync(client, key, project, "{", HttpStatusCode.BadRequest, "request.invalid");
        await RawProblemAsync(client, key, project, """{"steps":[],"steps":[]}""", HttpStatusCode.BadRequest, "request.invalid");
        var text = ContractCheck.Skip(RawTx(key, project, "{}"));
        text.Content = new StringContent("{}", Encoding.UTF8, "text/plain");
        await ProblemAsync(await client.SendAsync(text, Cancel), HttpStatusCode.UnsupportedMediaType, "request.unsupported_media_type");

        // 2. Unknown keys, a known key the op does not take included, before any shape failure.
        var unknown = await RawProblemAsync(client, key, project, $$$"""
            {"steps":[{"op":"update","table":"orders","row_id":"{{{Missing}}}","data":{},"rows":[],"ref":"x"},{"op":"delete","table":"orders","select":"id"},{"op":"nope","bad":1}],"extra":1}
            """, HttpStatusCode.BadRequest, "request.unknown_field");
        Assert.Equal(["body extra unknown_field", "body steps[0].rows unknown_field", "body steps[0].ref unknown_field", "body steps[1].select unknown_field", "body steps[2].bad unknown_field"],
            Errors(unknown));

        // 3. Shape, every failure at once.
        var shape = await RawProblemAsync(client, key, project, $$$"""
            {"steps":[
              {"table":"orders"},
              {"op":"create","table":"orders"},
              {"op":"update","table":"orders","row_id":"{{{Missing}}}","row_ref":"x","data":{"total":1}},
              {"op":"delete","table":"orders","row_id":"nope"},
              {"op":"create","table":"orders","ref":"Bad","data":{}},
              {"op":"create","table":"orders","ref":"o","data":{}},
              {"op":"create","table":"orders","ref":"o","data":{}},
              {"op":"delete","table":"products","row_ref":"o"},
              {"op":"update","table":"orders","row_ref":"later","data":{}},
              {"op":"create","table":"orders","data":{},"select":""},
              {"op":"create_many","table":"orders","rows":[]},
              {"op":"delete","table":"orders"},
              {"op":"update","table":5,"row_id":"{{{Missing}}}","data":{"total":1},"filter":7},
              {"op":"create","table":"orders","ref":"later","data":{}}
            ]}
            """, HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal(
        [
            "body steps[0].op required", "body steps[1].data required", "body steps[2].row_ref invalid_value", "body steps[3].row_id invalid_value",
            "body steps[4].ref invalid_value", "body steps[6].ref invalid_value", "body steps[7].row_ref invalid_value", "body steps[8].row_ref invalid_value",
            "body steps[8].data required", "body steps[9].select invalid_value", "body steps[10].rows too_short", "body steps[11].row_id required",
            "body steps[12].table invalid_type", "body steps[12].filter invalid_type",
        ], Errors(shape));
        await RawProblemAsync(client, key, project, """{"steps":[]}""", HttpStatusCode.BadRequest, "request.validation_failed");
        await RawProblemAsync(client, key, project, "[]", HttpStatusCode.BadRequest, "request.validation_failed");

        // 4. Tables: hostile names before the transaction opens, then a missing table, never echoing a bad name.
        var hostile = await client.TxProblemAsync(key, project, HttpStatusCode.NotFound, "db.table_not_found",
            new { op = "create", table = "orders", data = new { total = 1 } },
            new { op = "create", table = "nothing", data = new { total = 1 } },
            new { op = "create", table = "x\"; DROP TABLE orders; --", data = new { total = 1 } });
        Assert.Equal("Step 2 (create a table): This project has no table by that name.", hostile.GetProperty("detail").GetString());
        Assert.Equal(["body steps[2].table not_found"], Errors(hostile));
        var missing = await client.TxProblemAsync(key, project, HttpStatusCode.NotFound, "db.table_not_found",
            new { op = "create", table = "orders", data = new { total = 1 } },
            new { op = "create", table = "nothing", data = new { total = 1 } });
        Assert.Equal(["body steps[1].table not_found"], Errors(missing));
        await client.TxProblemAsync(key, project, HttpStatusCode.NotFound, "db.table_not_found", new { op = "create", table = "transactions", data = new { total = 1 } });

        // 5. Contents: unknown columns in filter or select, then unknown fields, then everything else, across steps.
        var columns = await client.TxProblemAsync(key, project, HttpStatusCode.BadRequest, "db.column_not_found",
            new { op = "create", table = "orders", data = new { nope = 1 }, select = "id,ghost" },
            new { op = "update", table = "orders", row_id = Missing, data = new { total = "x" }, filter = "phantom.eq.1" });
        Assert.Equal(["body steps[0].select not_found", "body steps[1].filter[0] not_found"], Errors(columns));
        var fields = await client.TxProblemAsync(key, project, HttpStatusCode.BadRequest, "request.unknown_field",
            new { op = "create", table = "orders", data = new { totl = 1 } },
            new { op = "update", table = "orders", row_id = Missing, data = new { total = "x" } });
        Assert.Equal(["body steps[0].data.totl unknown_field"], Errors(fields));
        Assert.Equal("Step 0 (create orders): The field 'steps[0].data.totl' is not known.", fields.GetProperty("detail").GetString());
        Assert.Contains("total", fields.GetProperty("hint").GetString(), StringComparison.Ordinal);
        var values = await client.TxProblemAsync(key, project, HttpStatusCode.BadRequest, "request.validation_failed",
            new { op = "create_many", table = "order_items", rows = new object[] { new { sku = "a" }, new { sku = 5 } } },
            new { op = "update", table = "orders", row_id = Missing, data = new { total = "x" }, filter = "total.eq" },
            new { op = "create", table = "orders", data = new Dictionary<string, object> { ["id"] = Missing } });
        Assert.Equal(["body steps[1].filter invalid_value", "body steps[0].rows[1].sku invalid_type", "body steps[1].data.total invalid_type", "body steps[2].data.id read_only"],
            Errors(values));

        Assert.Empty(await client.ListAsync(key, project, "orders"));
        Assert.Empty(await client.ListAsync(key, project, "order_items"));
        Assert.Empty(await OutboxAsync(owner, project));
    }

    // covers: AC-4
    [Fact]
    public async Task A_failure_names_its_step_and_field()
    {
        var (host, client, owner, project, key) = await StartAsync();
        await using var _h = host;
        using var _c = client;

        var relation = await client.TxProblemAsync(key, project, (HttpStatusCode)422, "db.relation_not_found",
            new { op = "create", table = "orders", data = new { total = 1 } },
            new { op = "create", table = "order_items", data = new { order_id = Missing, sku = "a" } });
        Assert.StartsWith("Step 1 (create order_items): ", relation.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(["body steps[1].data.order_id not_found"], Errors(relation));

        var many = await client.TxProblemAsync(key, project, (HttpStatusCode)422, "db.relation_not_found",
            new { op = "create_many", table = "order_items", rows = new object[] { new { sku = "a" }, new { order_id = Missing, sku = "b" } } });
        Assert.Equal(["body steps[0].rows[1].order_id not_found"], Errors(many));

        // A parent an earlier step deleted fails the foreign key (23503), named under the step.
        var deleted = await client.TxProblemAsync(key, project, (HttpStatusCode)422, "db.relation_not_found",
            new { op = "create", table = "orders", @ref = "o", data = new { total = 1 } },
            new { op = "delete", table = "orders", row_ref = "o" },
            new { op = "create", table = "order_items", data = new Dictionary<string, object> { ["order_id"] = Ref("o"), ["sku"] = "a" } });
        Assert.Equal(["body steps[2].data.order_id not_found"], Errors(deleted));

        var row = await client.TxProblemAsync(key, project, HttpStatusCode.NotFound, "db.row_not_found",
            new { op = "update", table = "orders", row_id = Missing, data = new { total = 2 } });
        Assert.Equal(["body steps[0] step_failed"], Errors(row));
        Assert.Equal("Step 0 (update orders): " + row.GetProperty("errors")[0].GetProperty("detail").GetString(), row.GetProperty("detail").GetString());

        var syntax = await client.TxProblemAsync(key, project, HttpStatusCode.BadRequest, "request.validation_failed",
            new { op = "delete", table = "orders", row_id = Missing, filter = "total.wat.1" });
        Assert.Equal(["body steps[0].filter invalid_value"], Errors(syntax));
        Assert.Empty(await OutboxAsync(owner, project));
    }

    // covers: AC-6
    [Fact]
    public async Task Refs_link_steps_and_are_checked_before_anything_runs()
    {
        var (host, client, owner, project, key) = await StartAsync();
        await using var _h = host;
        using var _c = client;

        var refused = await client.TxProblemAsync(key, project, HttpStatusCode.BadRequest, "request.validation_failed",
            new { op = "create", table = "orders", @ref = "o", data = new { total = 1 } },
            new { op = "create", table = "order_items", data = new Dictionary<string, object> { ["order_id"] = Ref("nope") } },
            new { op = "create", table = "order_items", data = new Dictionary<string, object> { ["order_id"] = Ref("later") } },
            new { op = "create", table = "nodes", @ref = "self", data = new Dictionary<string, object> { ["parent_id"] = Ref("self") } },
            new { op = "create", table = "docs", data = new Dictionary<string, object> { ["order_id"] = Ref("self") } },
            new { op = "create", table = "order_items", data = new Dictionary<string, object> { ["order_id"] = new Dictionary<string, object> { ["$ref"] = 1 } } },
            new { op = "create", table = "order_items", data = new Dictionary<string, object> { ["order_id"] = new Dictionary<string, object> { ["$ref"] = "o", ["x"] = 1 } } },
            new { op = "create", table = "products", data = new Dictionary<string, object> { ["sku"] = Ref("o") } },
            new { op = "create", table = "orders", @ref = "later", data = new { total = 1 } });
        Assert.Equal(
        [
            "body steps[1].data.order_id invalid_value", "body steps[2].data.order_id invalid_value", "body steps[3].data.parent_id invalid_value",
            "body steps[4].data.order_id invalid_value", "body steps[5].data.order_id invalid_value", "body steps[6].data.order_id invalid_value",
            "body steps[7].data.sku invalid_type",
        ], Errors(refused));

        // A json column stores the marker as data; a self referencing table takes a ref to an earlier node; IDs ascend
        // across create and create_many.
        var results = await client.RunTxAsync(key, project,
            new { op = "create", table = "orders", @ref = "o", data = new { total = 1 } },
            new { op = "create", table = "docs", data = new Dictionary<string, object> { ["meta"] = Ref("o"), ["order_id"] = Ref("o") } },
            new { op = "create_many", table = "order_items", rows = new[] { new Dictionary<string, object> { ["order_id"] = Ref("o"), ["sku"] = "x" }, new Dictionary<string, object> { ["sku"] = "y" } } },
            new { op = "create", table = "nodes", @ref = "root", data = new { name = "root" } },
            new { op = "create", table = "nodes", data = new Dictionary<string, object> { ["name"] = "leaf", ["parent_id"] = Ref("root") } });
        var orderId = results[0].GetProperty("row").GetProperty("id").GetString();
        var doc = results[1].GetProperty("row");
        Assert.Equal("""{"$ref":"o"}""", doc.GetProperty("meta").GetRawText());
        Assert.Equal(orderId, doc.GetProperty("order_id").GetString());
        Assert.Equal(orderId, results[2].GetProperty("rows")[0].GetProperty("order_id").GetString());
        Assert.Equal(results[3].GetProperty("row").GetProperty("id").GetString(), results[4].GetProperty("row").GetProperty("parent_id").GetString());
        var ids = new List<string>
        {
            results[0].GetProperty("row").GetProperty("id").GetString()!, doc.GetProperty("id").GetString()!,
            results[2].GetProperty("rows")[0].GetProperty("id").GetString()!, results[2].GetProperty("rows")[1].GetProperty("id").GetString()!,
            results[3].GetProperty("row").GetProperty("id").GetString()!, results[4].GetProperty("row").GetProperty("id").GetString()!,
        };
        Assert.Equal(ids.Order(StringComparer.Ordinal), ids);
        Assert.Equal(6, (await OutboxAsync(owner, project)).Count);
    }

    // covers: AC-5, AC-9
    [Fact]
    public async Task Limits_hold_across_steps()
    {
        var (host, client, _, project, key) = await StartAsync();
        await using var _h = host;
        using var _c = client;

        var tooMany = await client.TxProblemAsync(key, project, HttpStatusCode.BadRequest, "request.validation_failed",
            [.. Enumerable.Range(0, 101).Select(_ => (object)new { op = "create", table = "orders", data = new { total = 1 } })]);
        Assert.Equal(["body steps too_long"], Errors(tooMany));

        var rows = Enumerable.Range(0, 1_000).Select(i => new { sku = $"s{i}" }).ToArray();
        var tooManyRows = await client.TxProblemAsync(key, project, HttpStatusCode.BadRequest, "request.validation_failed",
            new { op = "create_many", table = "order_items", rows },
            new { op = "create", table = "orders", data = new { total = 1 } });
        Assert.Equal(["body steps too_long"], Errors(tooManyRows));

        var longFilter = await client.TxProblemAsync(key, project, HttpStatusCode.BadRequest, "request.validation_failed",
            new { op = "delete", table = "orders", row_id = Missing, filter = "total.eq." + new string('1', 4_100) });
        Assert.Equal(["body steps[0].filter too_long"], Errors(longFilter));

        // A json value at the limit fits in data and in rows; one level more is refused under its step.
        static string Deep(int levels) => string.Concat(Enumerable.Repeat("{\"a\":", levels)) + "1" + new string('}', levels);
        var limit = Deep(32);
        var body = $$$"""{"steps":[{"op":"create","table":"docs","data":{"meta":{{{limit}}}}},{"op":"create_many","table":"docs","rows":[{"meta":{{{limit}}}}]}]}""";
        var answer = await client.SendAsync(RawTx(key, project, body), Cancel);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var tooDeep = await RawProblemAsync(client, key, project, $$$"""{"steps":[{"op":"create","table":"docs","data":{"meta":{{{Deep(33)}}}}}]}""",
            HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal(["body steps[0].data.meta invalid_value"], Errors(tooDeep));
        Assert.Equal(1_000, (await client.RunTxAsync(key, project, new { op = "create_many", table = "order_items", rows, select = "id" }))[0].GetProperty("rows").GetArrayLength());
    }
}
