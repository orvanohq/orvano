using System.Text.Json.Nodes;
using Orvano.Infrastructure.Redaction;
using Orvano.Wire.Mcp;

namespace Orvano.UnitTests;

/// <summary>The pure parts of spec 0069: resource URIs, the scrub, the config and events documents, and the prompts.</summary>
public sealed class McpResourcePromptUnitTests
{
    private const string RequestId = "req_01jbz8x6f6m9q4w3e2r1t0y9v8";

    private static JsonObject Committed()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Orvano.slnx")))
        {
            directory = directory.Parent;
        }

        return JsonNode.Parse(File.ReadAllText(Path.Combine(directory!.FullName, "contract", "openapi.json")))!.AsObject();
    }

    // covers: AC-6, AC-7
    [Theory]
    [InlineData("orvano://project/config", McpResourceKind.Config, null)]
    [InlineData("orvano://schema", McpResourceKind.Schema, null)]
    [InlineData("orvano://events", McpResourceKind.Events, null)]
    [InlineData("orvano://schema#tables", McpResourceKind.Schema, null)]
    [InlineData("orvano://docs/start/mcp", McpResourceKind.Doc, "start/mcp")]
    [InlineData("orvano://docs/start%2Fmcp", McpResourceKind.Doc, "start/mcp")]
    [InlineData("orvano://docs/start/mcp#tools", McpResourceKind.Doc, "start/mcp")]
    [InlineData("orvano://docs/Start/MCP", McpResourceKind.Doc, "Start/MCP")]
    public void A_known_uri_parses(string uri, McpResourceKind kind, string? slug)
    {
        Assert.True(McpResourceUri.TryParse(uri, out var parsed));
        Assert.Equal(kind, parsed.Kind);
        Assert.Equal(slug, parsed.Slug);
    }

    // covers: AC-7
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://orvano.dev/docs/start/mcp/")]
    [InlineData("ORVANO://schema")]
    [InlineData("orvano://docs/")]
    [InlineData("orvano://project")]
    [InlineData("orvano://project/config?x=1")]
    [InlineData("orvano://docs/start/mcp?x=1")]
    [InlineData("orvano://docs/start%2")]
    [InlineData("orvano://docs/start%zz")]
    [InlineData("orvano://docs/%C3%28")]
    [InlineData("orvano://unknown")]
    public void An_unknown_or_malformed_uri_does_not_parse(string? uri) => Assert.False(McpResourceUri.TryParse(uri, out _));

    // covers: AC-7
    [Fact]
    public void A_uri_over_512_characters_does_not_parse_even_when_its_slug_would()
    {
        var slug = string.Join('/', Enumerable.Repeat("abcdefgh", 60));
        Assert.False(McpResourceUri.TryParse(McpResources.DocsPrefix + slug, out _));
        Assert.False(McpResources.IsSlug(slug));
        Assert.Equal("No docs page that slug. Call search_docs to find one.", McpResources.MissingDocMessage("Start/MCP"));
        Assert.Equal("No docs page start/nope. Call search_docs to find one.", McpResources.MissingDocMessage("start/nope"));
    }

    // covers: AC-2
    [Fact]
    public void The_fixed_entries_list_the_schema_only_with_database_read()
    {
        Assert.Equal(["orvano://project/config", "orvano://events"], McpResources.Fixed(["storage.read", "admin"]).Select(e => e.Uri));
        Assert.Equal(["orvano://project/config", "orvano://schema", "orvano://events"], McpResources.Fixed(["database.read"]).Select(e => e.Uri));
    }

    // covers: AC-21, AC-23
    [Fact]
    public void The_scrub_hides_secret_values_and_keeps_switches_and_names()
    {
        Assert.Equal(CredentialPatterns.Prefixes, McpRedaction.Prefixes);
        var node = JsonNode.Parse("""
            {
              "password": { "enabled": true, "min_length": 8 },
              "ora_ABCDEFGHJKMNPQRSTVWXYZ0123456789": "a name is kept",
              "default": "ork_0123456789ABCDEFGHJKMNPQ",
              "list": ["see whsec_c2VjcmV0c2VjcmV0c2VjcmV0", "orf_eyJhIjoxfQabcdefghijk.tag", "ore_short"],
              "jwt": "Bearer eyJhbGciOiJFUzI1NiJ9.eyJzdWIiOiJ1In0.c2ln",
              "url": "https://user:hunter2@hooks.example.com/x",
              "plain": "token: not a secret shape"
            }
            """)!;
        McpRedaction.Scrub(node);
        var text = node.ToJsonString();
        Assert.True(node["password"]!["enabled"]!.GetValue<bool>());
        Assert.Contains("ora_ABCDEFGHJKMNPQRSTVWXYZ0123456789", text, StringComparison.Ordinal);
        Assert.Equal("ork_[redacted]", node["default"]!.GetValue<string>());
        Assert.Equal("see whsec_[redacted]", node["list"]![0]!.GetValue<string>());
        Assert.Equal("orf_[redacted]", node["list"]![1]!.GetValue<string>());
        Assert.Equal("ore_short", node["list"]![2]!.GetValue<string>());
        Assert.Equal("Bearer [redacted]", node["jwt"]!.GetValue<string>());
        Assert.Equal("https://user:[redacted]@hooks.example.com/x", node["url"]!.GetValue<string>());
        Assert.Equal("token: not a secret shape", node["plain"]!.GetValue<string>());
    }

    // covers: AC-21
    [Theory]
    [InlineData("https://hooks.example.com/", "https://hooks.example.com")]
    [InlineData("https://hooks.example.com", "https://hooks.example.com")]
    [InlineData("https://hooks.example.com/t/0123secret?key=abc#x", "https://hooks.example.com/…")]
    [InlineData("http://user:pass@127.0.0.1:8080/hook", "http://127.0.0.1:8080/…")]
    [InlineData("not a url", "[redacted]")]
    public void A_webhook_url_is_cut_to_its_origin(string url, string shown) => Assert.Equal(shown, McpConfigShapes.OriginOf(url));

    // covers: AC-4
    [Fact]
    public void The_config_document_keeps_answered_sections_lists_the_rest_and_fits_the_cap()
    {
        var plan = McpProjectConfig.Plan("prj_01jbz8x6f6m9q4w3e2r1t0y9u8");
        Assert.Equal(["project", "auth", "database", "storage", "functions", "secrets", "realtime", "webhooks", "topics", "templates"], plan.Select(p => p.Name));
        Assert.Equal("/v1/projects/prj_01jbz8x6f6m9q4w3e2r1t0y9u8", plan[0].Path);
        Assert.All(plan.Skip(3), p => Assert.EndsWith("?limit=100", p.Path, StringComparison.Ordinal));

        var big = new string('x', 5_000);
        var reads = new List<McpConfigRead>
        {
            new(plan[0], JsonNode.Parse("""{"id":"prj_1","organization_id":"org_1","name":"recipes","created_at":"2026-01-01T00:00:00Z","updated_at":"x"}""")!.AsObject(), null),
            new(plan[1], null, "auth.scope_required"),
            new(plan[2], JsonNode.Parse("""{"version":3,"updated_at":null,"tables":[{"name":"notes","columns":[]},{"name":"recipes"}]}""")!.AsObject(), null),
            new(plan[3], JsonNode.Parse("""{"data":[{"id":"bkt_1","name":"photos","public":false,"max_file_size":1,"allowed_mime_types":[],"rules":{},"created_at":"x"}],"next_cursor":"c"}""")!.AsObject(), null),
            new(plan[4], null, "internal.error"),
            new(plan[5], JsonNode.Parse("""{"data":[{"name":"STRIPE_KEY","created_at":"x"}],"next_cursor":null}""")!.AsObject(), null),
            new(plan[6], null, McpProjectConfig.TooLarge),
            new(plan[7], JsonNode.Parse("""{"data":[{"id":"whk_1","url":"https://hooks.example.com/t/secret?k=v","events":["*"],"description":"d","enabled":true,"secret_rotated_at":null}],"next_cursor":null}""")!.AsObject(), null),
            new(plan[8], JsonNode.Parse($$"""{"data":[{"id":"top_1","key":"news","name":"{{big}}","self_service":true,"subscriber_count":3}],"next_cursor":null}""")!.AsObject(), null),
            new(plan[9], JsonNode.Parse("""{"data":[{"key":"welcome","name":"Welcome","subject":"Hi ork_0123456789ABCDEFGHJKMNPQ","variables":["name"],"description":"x"}],"next_cursor":null}""")!.AsObject(), null),
        };

        var whole = McpProjectConfig.Build(reads, 1_000_000);
        Assert.Equal("orvano.config/preview", whole["format"]!.GetValue<string>());
        Assert.Equal("""{"id":"prj_1","name":"recipes","created_at":"2026-01-01T00:00:00Z"}""", whole["project"]!.ToJsonString());
        Assert.Equal("""{"version":3,"tables":["notes","recipes"],"details":"orvano://schema"}""", whole["database"]!.ToJsonString());
        Assert.True(whole["storage"]!["truncated"]!.GetValue<bool>());
        Assert.Null(whole["secrets"]!["truncated"]);
        Assert.Equal("""["STRIPE_KEY"]""", whole["secrets"]!["names"]!.ToJsonString());
        Assert.Equal("https://hooks.example.com/…", whole["webhooks"]!["webhooks"]![0]!["url"]!.GetValue<string>());
        Assert.Equal("Hi ork_[redacted]", whole["templates"]!["templates"]![0]!["subject"]!.GetValue<string>());
        Assert.Null(whole["auth"]);
        Assert.Equal(
            """[{"section":"auth","code":"auth.scope_required","scope":"auth.read"},{"section":"functions","code":"internal.error"},{"section":"realtime","code":"too_large"}]""",
            whole["omitted"]!.ToJsonString());

        // Over the cap, sections leave from the end until it fits; the project stays.
        var small = McpProjectConfig.Build(reads, 3_000);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(small.ToJsonString()) <= 3_000);
        Assert.NotNull(small["project"]);
        Assert.Null(small["topics"]);
        Assert.Null(small["templates"]);
        Assert.Contains(small["omitted"]!.AsArray(), o => o!["section"]!.GetValue<string>() == "topics" && o["code"]!.GetValue<string>() == "too_large");
    }

    // covers: AC-5
    [Fact]
    public void The_events_document_keeps_only_deliverable_types_unchanged_and_in_order()
    {
        var catalog = JsonNode.Parse("""
            {"version":"1","envelope":{"type":"object"},"events":[
              {"type":"db.row.created","summary":"s","description":"d","resource":"table","payload":{"type":"object"},"extra":1},
              {"type":"account.created","summary":"s","description":"d","payload":{}},
              {"type":"db.row","summary":"s","description":"d","payload":{}},
              {"type":"storage.file.created","summary":"s","description":"d","resource":"bucket","payload":{}}
            ]}
            """)!.AsObject();
        var document = McpEvents.Build(catalog, new HashSet<string>(["db.row.created", "storage.file.created"], StringComparer.Ordinal));
        Assert.Equal("""{"type":"object"}""", document["envelope"]!.ToJsonString());
        Assert.Equal(["db.row.created", "storage.file.created"], document["events"]!.AsArray().Select(e => e!["type"]!.GetValue<string>()));
        Assert.Equal("""{"type":"db.row.created","summary":"s","description":"d","resource":"table","payload":{"type":"object"}}""", document["events"]![0]!.ToJsonString());
        Assert.Equal(McpEvents.Receive, document["receive"]!.GetValue<string>());
    }

    // covers: AC-13
    [Fact]
    public void The_prompts_are_listed_in_name_order_with_their_arguments()
    {
        Assert.Equal(["add_auth", "debug_request", "design_schema", "scaffold_app"], McpPrompts.All.Select(p => p.Name));
        Assert.Equal(["framework", "idea"], McpPrompts.ScaffoldApp.Arguments.Select(a => a.Name));
        Assert.True(McpPrompts.ScaffoldApp.Arguments[0].Required);
        Assert.False(McpPrompts.AddAuth.Arguments[0].Required);
    }

    // covers: AC-18
    [Theory]
    [InlineData("scaffold_app", """{"framework":"rails"}""", "framework is one of next, flutter, typescript, dart")]
    [InlineData("scaffold_app", """{}""", "framework is required")]
    [InlineData("scaffold_app", """{"framework":"  "}""", "framework is required")]
    [InlineData("scaffold_app", """{"framework":"next","colour":"crimson"}""", "takes no argument named colour")]
    [InlineData("scaffold_app", """{"framework":"next","Bad Name!":"x"}""", "takes no argument named that")]
    [InlineData("design_schema", """{}""", "idea is required")]
    [InlineData("debug_request", """{"request_id":"abc"}""", "request_id is a request ID")]
    [InlineData("debug_request", """{"request_id":"usr_01jbz8x6f6m9q4w3e2r1t0y9v8"}""", "request_id is a request ID")]
    [InlineData("add_auth", """{"methods":"LONG"}""", "methods is at most 200 characters")]
    public void Bad_arguments_are_refused_with_the_rule_and_never_the_value(string name, string json, string message)
    {
        var arguments = JsonNode.Parse(json)!.AsObject().ToDictionary(p => p.Key, p => p.Value!.GetValue<string>().Replace("LONG", new string('m', 201), StringComparison.Ordinal));
        Assert.False(McpPrompts.Check(McpPrompts.Find(name)!, arguments, out _, out var error));
        Assert.Contains(message, error, StringComparison.Ordinal);
        Assert.DoesNotContain("rails", error, StringComparison.Ordinal);
        Assert.DoesNotContain("crimson", error, StringComparison.Ordinal);
    }

    // covers: AC-14 to AC-19
    [Fact]
    public void A_prompt_fills_its_arguments_drops_a_blank_optional_one_and_names_missing_scopes()
    {
        Assert.True(McpPrompts.Check(McpPrompts.ScaffoldApp, new Dictionary<string, string> { ["framework"] = "flutter", ["idea"] = " " }, out var values, out _));
        Assert.False(values.ContainsKey("idea"));
        var text = McpPrompts.Render(McpPrompts.ScaffoldApp, values, ["database.read", "database.write", "storage.write"]);
        Assert.StartsWith("Build a Flutter app on this Orvano project.\n\nWork in this order:\n1. Read the resource orvano://project/config", text, StringComparison.Ordinal);
        Assert.Contains("call get_doc with the slug sdks/flutter", text, StringComparison.Ordinal);
        Assert.DoesNotContain("This token lacks", text, StringComparison.Ordinal);

        var narrow = McpPrompts.Render(McpPrompts.ScaffoldApp, values, ["database.read"]);
        Assert.EndsWith("\n\nThis token lacks database.write and storage.write, which these steps need; ask a person to issue a token with them.", narrow, StringComparison.Ordinal);

        Assert.True(McpPrompts.Check(McpPrompts.AddAuth, null, out var none, out _));
        var auth = McpPrompts.Render(McpPrompts.AddAuth, none, []);
        Assert.StartsWith("Add sign up and sign in to this your framework app with Orvano Auth.\n", auth, StringComparison.Ordinal);
        Assert.Contains("find the SDK guide for your framework with search_docs", auth, StringComparison.Ordinal);
        Assert.EndsWith("This token lacks auth.read and auth.write, which these steps need; ask a person to issue a token with them.", auth, StringComparison.Ordinal);

        Assert.True(McpPrompts.Check(McpPrompts.DebugRequest, new Dictionary<string, string> { ["request_id"] = RequestId, ["notes"] = "It said 403." }, out var debug, out _));
        var debugText = McpPrompts.Render(McpPrompts.DebugRequest, debug, ["logs.read"]);
        Assert.StartsWith($"Find out why the request {RequestId} failed and fix the cause. What the person saw: It said 403.\n\nSteps:\n1. Call explain_error", debugText, StringComparison.Ordinal);

        Assert.True(McpPrompts.Check(McpPrompts.DesignSchema, new Dictionary<string, string> { ["idea"] = "Recipes with photos." }, out var design, out _));
        Assert.StartsWith("Design the database tables for this idea: Recipes with photos.\n\nSteps:\n1. Read the resource orvano://schema", McpPrompts.Render(McpPrompts.DesignSchema, design, ["database.read", "database.write"]), StringComparison.Ordinal);
    }

    // covers: AC-19
    [Fact]
    public void Every_tool_a_prompt_names_is_a_tool_of_the_contract()
    {
        var tools = Committed()["paths"]!.AsObject()
            .SelectMany(p => p.Value!.AsObject())
            .Select(o => o.Value?["x-mcp"]?["tool"]?.GetValue<string>())
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        Assert.All(McpPrompts.MentionedTools, t => Assert.Contains(t, tools));

        var everything = string.Join('\n', McpPrompts.All.Select(p =>
        {
            var values = p.Arguments.ToDictionary(a => a.Name, a => a.Values?[0] ?? (a.RequestId ? RequestId : "x"));
            return McpPrompts.Render(p, values, []);
        }));
        foreach (System.Text.RegularExpressions.Match word in System.Text.RegularExpressions.Regex.Matches(everything, @"\b[a-z]+(_[a-z]+)+\b"))
        {
            if (word.Value is "sign_in" or "dry_run" or "snake_case" or "created_at" or "updated_at" or "owner_id" or "magic_link" or "request_id"
                or "auth_read" or "add_auth" or "design_schema" or "scaffold_app" or "debug_request" or "scope_required" or "role_required")
            {
                continue;
            }

            Assert.Contains(word.Value, McpPrompts.MentionedTools);
        }
    }
}
