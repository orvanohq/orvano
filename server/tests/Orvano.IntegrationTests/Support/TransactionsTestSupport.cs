using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Helpers for the server transaction tests (spec 0038).</summary>
public static class TransactionsTestSupport
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>A shop: <c>orders</c>, <c>order_items</c> (a cascade relation to orders, a unique sku) and <c>products</c> (a unique sku and a stock).</summary>
    public static readonly object[] Shop =
    [
        CreateTable("orders"), AddColumn("orders", "total", "integer"),
        CreateTable("order_items"), AddColumn("order_items", "order_id", "relation", references: "orders", onDelete: "cascade"),
        AddColumn("order_items", "sku", "text", unique: true),
        CreateTable("products"), AddColumn("products", "sku", "text", unique: true), AddColumn("products", "stock", "integer"),
    ];

    /// <summary>A transaction request with a bearer credential (a key, agent or user token), or none.</summary>
    public static HttpRequestMessage Tx(string? bearer, string project, object body, string query = "") =>
        WithKey(HttpMethod.Post, "/v1/db/transactions" + query, bearer, project, body);

    /// <summary>A transaction request with a raw JSON body.</summary>
    public static HttpRequestMessage RawTx(string? bearer, string project, string body)
    {
        var request = WithKey(HttpMethod.Post, "/v1/db/transactions", bearer, project);
        request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        return request;
    }

    /// <summary>Runs a transaction that must commit and answers its <c>results</c>.</summary>
    public static async Task<List<JsonElement>> RunTxAsync(this HttpClient client, string? bearer, string project, params object[] steps)
    {
        var answer = await AuthTestSupport.JsonAsync(await client.SendAsync(Tx(bearer, project, new { steps }), Cancel), HttpStatusCode.OK, Cancel);
        return [.. answer.GetProperty("results").EnumerateArray()];
    }

    /// <summary>Runs a transaction that must fail and answers the problem.</summary>
    public static async Task<JsonElement> TxProblemAsync(this HttpClient client, string? bearer, string project, HttpStatusCode status, string code, params object[] steps) =>
        await ApiTestHost.ProblemAsync(await client.SendAsync(Tx(bearer, project, new { steps }), Cancel), status, code);

    /// <summary>The <c>{"$ref": name}</c> marker.</summary>
    public static Dictionary<string, string> Ref(string name) => new() { ["$ref"] = name };
}
