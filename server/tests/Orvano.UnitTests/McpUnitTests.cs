using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Orvano.Wire.Mcp;

namespace Orvano.UnitTests;

/// <summary>The pure parts of spec 0035: tools from the contract, the lint, the argument rules and the result mapping.</summary>
public sealed class McpUnitTests
{
    private const string Docs = "https://orvano.dev";
    private const string LongEnough = "Does a thing that a model can read about in at least forty characters.";

    private static JsonObject Committed()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Orvano.slnx")))
        {
            directory = directory.Parent;
        }

        return JsonNode.Parse(File.ReadAllText(Path.Combine(directory!.FullName, "contract", "openapi.json")))!.AsObject();
    }

    private static Dictionary<string, JsonElement> Args(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    // A one operation document; change the operation to make each lint case.
    private static JsonObject Doc(string method, JsonObject operation, string path = "/v1/things/{thing}") => new()
    {
        ["paths"] = new JsonObject { [path] = new JsonObject { [method] = operation } },
        ["components"] = new JsonObject
        {
            ["schemas"] = new JsonObject
            {
                ["Thing"] = new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("name"),
                    ["properties"] = new JsonObject
                    {
                        ["name"] = new JsonObject { ["type"] = "string", ["description"] = "The name." },
                        ["size"] = new JsonObject { ["$ref"] = "#/components/schemas/Size", ["description"] = "How big." },
                    },
                },
                ["Size"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 },
            },
        },
    };

    private static JsonObject Op(string tool = "make_thing", bool destructive = false, bool dryRun = true, bool body = true, string? scope = "database.write",
        JsonArray? parameters = null, string title = "Make a thing", string description = LongEnough)
    {
        var operation = new JsonObject
        {
            ["operationId"] = "thing.make",
            ["parameters"] = parameters ?? new JsonArray(new JsonObject { ["name"] = "thing", ["in"] = "path", ["required"] = true, ["schema"] = new JsonObject { ["type"] = "string" } }),
            ["x-orvano-sdk"] = new JsonObject { ["dry_run"] = dryRun, ["idempotency_key"] = true },
            ["x-mcp"] = new JsonObject { ["tool"] = tool, ["title"] = title, ["description"] = description, ["destructive"] = destructive },
        };
        if (scope is not null)
        {
            operation["x-orvano-agent-scope"] = scope;
        }

        if (body)
        {
            operation["requestBody"] = new JsonObject
            {
                ["content"] = new JsonObject { ["application/json"] = new JsonObject { ["schema"] = new JsonObject { ["$ref"] = "#/components/schemas/Thing" } } },
            };
        }

        return operation;
    }

    // ---- AC-4, AC-5: tools from the contract ---------------------------------------------------------------

    [Fact]
    public void The_committed_contract_gives_the_pinned_tools_with_closed_inlined_input_schemas()
    {
        var tools = McpTools.FromContract(Committed());
        Assert.Equal(["activate_function_deployment", "apply_migration", "configure_auth", "create_bucket", "create_database", "create_database_backup", "create_email_template", "create_function", "create_function_trigger",
            "create_room_rule", "create_site", "create_test_user", "create_webhook", "delete_bucket", "delete_function", "delete_function_trigger", "delete_room_rule",
            "delete_site", "deploy_function", "deploy_function_github", "deploy_site", "describe_schema", "explain_error", "generate_types", "get_auth_config", "get_deployment_status",
            "get_doc", "get_function_build_logs", "get_function_github_link", "get_function_logs", "get_logs", "get_project_overview", "get_project_usage", "get_realtime_stats",
            "get_site", "get_site_build_logs", "get_skill", "insert_rows", "invoke_function", "link_function_github", "list_buckets", "list_database_backups", "list_databases", "list_email_templates", "list_files",
            "list_function_builds", "list_function_deployments", "list_function_runs", "list_function_runtimes", "list_function_triggers", "list_functions", "list_pending_approvals",
            "list_room_rules", "list_secrets", "list_site_deployments", "list_sites", "list_users", "list_webhook_messages", "list_webhooks", "plan_migration", "promote_site_deployment",
            "query_rows", "replay_webhook_message", "request_database_delete", "rollback_site", "search_docs", "send_test_email", "send_test_webhook", "set_secret", "set_table_permissions", "update_function_trigger",
            "update_room_rule"],
            tools.Select(t => t.Name));
        foreach (var tool in tools)
        {
            Assert.False(tool.InputSchema["additionalProperties"]!.GetValue<bool>());
            Assert.DoesNotContain("\"$ref\"", tool.InputSchema.ToJsonString(), StringComparison.Ordinal);
            Assert.Equal(tool.Method == "GET", tool.ReadOnly);
            Assert.Equal(!tool.ReadOnly, tool.DryRun);
        }

        // Spec 0060: set_secret replaces a value, so it is destructive; deploy_function is not.
        Assert.True(tools.Single(t => t.Name == "set_secret").Destructive);
        Assert.False(tools.Single(t => t.Name == "deploy_function").Destructive);

        // Spec 0094, AC-22: request_database_delete only asks for a person's approval, so it is not destructive.
        Assert.False(tools.Single(t => t.Name == "request_database_delete").Destructive);

        // Spec 0062: invoke_function runs code that may change data; it is a client operation an agent reaches by scope.
        Assert.True(tools.Single(t => t.Name == "invoke_function").Destructive);
        Assert.Equal("functions.write", tools.Single(t => t.Name == "invoke_function").Scope);

        var apply = tools.Single(t => t.Name == "apply_migration");
        Assert.True(apply.Destructive);
        Assert.Equal(["database", "migration_id"], apply.PathArguments);
        var query = tools.Single(t => t.Name == "query_rows");
        Assert.Equal("database.read", query.Scope);
        Assert.Contains("filter", query.QueryArguments);
        Assert.Equal(["database", "table"], query.InputSchema["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal("none", tools.Single(t => t.Name == "get_project_overview").Scope);
        Assert.True(tools.Single(t => t.Name == "plan_migration").InputSchema["properties"]!.AsObject().ContainsKey("idempotency_key"));
    }

    [Fact]
    public void A_body_ref_is_inlined_with_its_sibling_description_and_required_carried_over()
    {
        var tool = Assert.Single(McpTools.FromContract(Doc("post", Op())));
        var properties = tool.InputSchema["properties"]!.AsObject();
        Assert.Equal(["thing", "name", "size", "dry_run", "idempotency_key"], properties.Select(p => p.Key));
        Assert.Equal("integer", properties["size"]!["type"]!.GetValue<string>());
        Assert.Equal("How big.", properties["size"]!["description"]!.GetValue<string>());
        Assert.Equal(["thing", "name"], tool.InputSchema["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(["name", "size"], tool.BodyArguments);
    }

    [Fact]
    public void Each_bad_mark_is_a_lint_problem()
    {
        var reserved = new JsonArray(new JsonObject { ["name"] = "dry_run", ["in"] = "query", ["schema"] = new JsonObject { ["type"] = "string" } });
        var nonScalar = new JsonArray(new JsonObject { ["name"] = "tags", ["in"] = "query", ["schema"] = new JsonObject { ["type"] = "array" } });
        var clash = new JsonArray(new JsonObject { ["name"] = "name", ["in"] = "query", ["schema"] = new JsonObject { ["type"] = "string" } });
        foreach (var (document, expected) in new (JsonObject, string)[]
        {
            (Doc("post", Op(tool: "Bad-Name")), "tool name must match"),
            (Doc("post", Op(title: new string('t', 61))), "title"),
            (Doc("post", Op(description: "Too short.")), "description"),
            (Doc("post", Op(scope: null)), "open to agent tokens"),
            (Doc("post", Op(dryRun: false)), "support dry run"),
            (Doc("get", Op(destructive: true, body: false)), "cannot be destructive"),
            (Doc("get", Op()), "cannot take a request body"),
            (Doc("post", Op(parameters: reserved)), "reserved name"),
            (Doc("get", Op(parameters: nonScalar, body: false)), "string, number, integer or boolean"),
            (Doc("post", Op(parameters: clash)), "two inputs are named name"),
        })
        {
            Assert.Contains(McpTools.Lint(document), p => p.Contains(expected, StringComparison.Ordinal));
            Assert.Throws<InvalidOperationException>(() => McpTools.FromContract(document));
        }

        var twice = Doc("post", Op());
        twice["paths"]!["/v1/other"] = new JsonObject { ["post"] = Op(parameters: []) };
        Assert.Contains(McpTools.Lint(twice), p => p.Contains("used twice", StringComparison.Ordinal));
    }

    [Fact]
    public void A_secret_response_operation_is_a_tool_only_when_it_withholds_the_secret_from_agents() // covers: AC-9 of spec 0067
    {
        var secret = Op();
        secret["x-orvano-sdk"]!["secret_response"] = true;
        Assert.Contains(McpTools.Lint(Doc("post", secret)), p => p.Contains("secret response", StringComparison.Ordinal));

        static JsonObject Withheld()
        {
            var operation = Op();
            operation["x-orvano-sdk"]!["secret_response"] = true;
            operation["x-mcp"]!["secret_withheld"] = true;
            return operation;
        }

        Assert.Empty(McpTools.Lint(Doc("post", Withheld())));
        Assert.Single(McpTools.FromContract(Doc("post", Withheld())));
    }

    [Theory]
    [InlineData("describe_schema", true)]
    [InlineData("abc", true)]
    [InlineData("ab", false)]
    [InlineData("Describe", false)]
    [InlineData("1tool", false)]
    [InlineData("tool-name", false)]
    public void Tool_names_follow_the_grammar(string name, bool valid) => Assert.Equal(valid, McpTools.IsValidName(name));

    // ---- AC-7: the argument rules ----------------------------------------------------------------------------

    [Fact]
    public void Arguments_become_one_request_with_the_body_in_contract_order()
    {
        var tool = McpTools.FromContract(Doc("post", Op())).Single();
        var (request, problems) = McpToolRequest.Build(tool, Args("""{"size":3,"idempotency_key":"k-1","name":"Ada","thing":"a b","dry_run":true}"""));
        Assert.Empty(problems);
        Assert.Equal("/v1/things/a b", request!.Path);
        Assert.Equal("/v1/things/a%20b", request.PathAndQuery);
        Assert.Equal("""{"name":"Ada","size":3}""", request.Body!.ToJsonString());
        Assert.True(request.DryRun);
        Assert.Equal("k-1", request.IdempotencyKey);

        var (empty, _) = McpToolRequest.Build(tool, Args("""{"thing":"x","name":null}"""));
        Assert.Null(empty);
    }

    [Theory]
    [InlineData("""{"thing":"x","name":"a","colour":"red"}""", "colour")]
    [InlineData("""{"thing":"x"}""", "name")]
    [InlineData("""{"thing":"x","name":null}""", "name")]
    [InlineData("""{"thing":"..","name":"a"}""", "thing")]
    [InlineData("""{"thing":".","name":"a"}""", "thing")]
    [InlineData("""{"thing":"","name":"a"}""", "thing")]
    [InlineData("""{"thing":"a/b","name":"a"}""", "thing")]
    [InlineData("""{"thing":"a%2fb","name":"a"}""", "thing")]
    [InlineData("""{"thing":"a\\b","name":"a"}""", "thing")]
    [InlineData("""{"thing":"a?b","name":"a"}""", "thing")]
    [InlineData("""{"thing":"a\u0001b","name":"a"}""", "thing")]
    [InlineData("""{"thing":3,"name":"a"}""", "thing")]
    [InlineData("""{"thing":"x","name":"a","dry_run":"yes"}""", "dry_run")]
    [InlineData("""{"thing":"x","name":"a","dry_run":null}""", "dry_run")]
    [InlineData("""{"thing":"x","name":"a","idempotency_key":null}""", "idempotency_key")]
    [InlineData("""{"thing":"x","name":"a","idempotency_key":""}""", "idempotency_key")]
    [InlineData("""{"thing":"x","name":"a","idempotency_key":"café"}""", "idempotency_key")]
    public void A_bad_argument_is_refused_by_name(string json, string argument)
    {
        var tool = McpTools.FromContract(Doc("post", Op())).Single();
        var (request, problems) = McpToolRequest.Build(tool, Args(json));
        Assert.Null(request);
        Assert.Contains(problems, p => p.StartsWith(argument + ":", StringComparison.Ordinal));
    }

    [Fact]
    public void Query_values_are_scalars_written_once()
    {
        var parameters = new JsonArray(
            new JsonObject { ["name"] = "thing", ["in"] = "path", ["required"] = true, ["schema"] = new JsonObject { ["type"] = "string" } },
            new JsonObject { ["name"] = "limit", ["in"] = "query", ["schema"] = new JsonObject { ["type"] = "integer" } },
            new JsonObject { ["name"] = "filter", ["in"] = "query", ["schema"] = new JsonObject { ["type"] = "string" } });
        var tool = McpTools.FromContract(Doc("get", Op(tool: "list_things", body: false, dryRun: false, parameters: parameters, scope: "database.read"))).Single();
        var (request, _) = McpToolRequest.Build(tool, Args("""{"thing":"t","limit":2.50,"filter":"a&b=c"}"""));
        Assert.Equal([new("limit", "2.50"), new KeyValuePair<string, string>("filter", "a&b=c")], request!.Query);
        Assert.Equal("/v1/things/t?limit=2.50&filter=a%26b%3Dc", request.PathAndQuery);
        Assert.Null(request.Body);
        Assert.Null(McpToolRequest.Build(tool, Args("""{"thing":"t","limit":null}""")).Request);
        Assert.Null(McpToolRequest.Build(tool, Args("""{"thing":"t","filter":["a"]}""")).Request);
    }

    // ---- AC-8: results ---------------------------------------------------------------------------------------

    private static Dictionary<string, string> Headers(params (string Name, string Value)[] headers) =>
        headers.ToDictionary(h => h.Name, h => h.Value, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void A_json_answer_is_the_structured_result_and_its_text()
    {
        var ok = McpToolOutcome.From(200, "application/json; charset=utf-8", Headers(), """{"id":"mig_1"}"""u8, false, Docs);
        Assert.False(ok.IsError);
        Assert.Equal("""{"id":"mig_1"}""", ok.Text);
        Assert.Equal(McpOutcomeKind.Ok, ok.Kind);

        var list = McpToolOutcome.From(200, "application/json", Headers(("Idempotency-Replayed", "true")), "[1,2]"u8, false, Docs);
        Assert.Equal("[1,2]", list.Structured["result"]!.ToJsonString());
        Assert.EndsWith("\n" + McpToolOutcome.ReplayedLine, list.Text, StringComparison.Ordinal);
        Assert.Equal("Done.\n" + McpToolOutcome.ReplayedLine, McpToolOutcome.From(204, null, Headers(("Idempotency-Replayed", "true")), [], false, Docs).Text);

        var done = McpToolOutcome.From(204, null, Headers(), [], false, Docs);
        Assert.Equal(("Done.", 0), (done.Text, done.Structured.Count));
    }

    [Fact]
    public void A_problem_becomes_a_tool_error_with_its_hint_fields_retry_and_request_id()
    {
        const string Problem = """
            {"type":"x","title":"t","status":409,"code":"idempotency.key_reused","detail":"The key was used.","hint":"old hint",
             "errors":[{"in":"body","field":"operations[0].table","code":"required","detail":"This field is required."}]}
            """;
        var outcome = McpToolOutcome.From(409, "application/problem+json", Headers(("Orvano-Request-Id", "req_1"), ("Retry-After", "5")),
            Encoding.UTF8.GetBytes(Problem), false, Docs);
        Assert.True(outcome.IsError);
        Assert.Equal(McpOutcomeKind.Refused, outcome.Kind);
        Assert.Equal("idempotency.key_reused", outcome.Code);
        Assert.Equal(string.Join('\n',
            "idempotency.key_reused: The key was used.",
            "Hint: " + McpToolOutcome.HintRewrites["idempotency.key_reused"],
            "body.operations[0].table: This field is required.",
            "Retry after: 5 s",
            "Request ID: req_1"), outcome.Text);
        Assert.Equal("req_1", outcome.Structured["request_id"]!.GetValue<string>());

        var server = McpToolOutcome.From(503, "application/problem+json", Headers(), """{"code":"service.unavailable","detail":"Down."}"""u8, false, Docs);
        Assert.Equal(McpOutcomeKind.Error, server.Kind);
    }

    [Fact]
    public void A_capped_or_unmappable_answer_is_a_tool_error_without_the_body()
    {
        var capped = McpToolOutcome.From(200, "application/json", Headers(("Orvano-Request-Id", "req_2")), """{"data":["""u8, true, Docs);
        Assert.Equal(("mcp.result_too_large", true), (capped.Code, capped.IsError));
        Assert.Contains("Request ID: req_2", capped.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("data", capped.Text, StringComparison.Ordinal);

        foreach (var (status, type) in new (int, string?)[] { (302, null), (200, "text/html") })
        {
            var odd = McpToolOutcome.From(status, type, Headers(("Orvano-Request-Id", "req_3")), "<html>"u8, false, Docs);
            Assert.Equal(("internal.error", McpOutcomeKind.Error), (odd.Code, odd.Kind));
            Assert.Contains("req_3", odd.Text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_four_mcp_codes_have_their_statuses()
    {
        Assert.Equal([("mcp.argument_invalid", 400), ("mcp.result_too_large", 413), ("mcp.agent_token_required", 401), ("mcp.origin_forbidden", 403)],
            McpErrors.All.Select(e => (e.Code, e.Status)));
    }
}
