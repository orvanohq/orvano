using System.Text.Json.Nodes;
using Orvano.Infrastructure.Redaction;
using Orvano.Wire.Config;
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
    [InlineData("orvano://databases", McpResourceKind.Databases, null)]
    [InlineData("orvano://events", McpResourceKind.Events, null)]
    [InlineData("orvano://databases#list", McpResourceKind.Databases, null)]
    [InlineData("orvano://databases/default/schema", McpResourceKind.DatabaseSchema, "default")]
    [InlineData("orvano://databases/analytics/schema#tables", McpResourceKind.DatabaseSchema, "analytics")]
    [InlineData("orvano://databases/Bad Name/schema", McpResourceKind.DatabaseSchema, "Bad Name")]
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
    [InlineData("ORVANO://databases")]
    [InlineData("orvano://schema")]
    [InlineData("orvano://databases/")]
    [InlineData("orvano://databases/schema")]
    [InlineData("orvano://databases//schema")]
    [InlineData("orvano://databases/a/b/schema")]
    [InlineData("orvano://databases/default")]
    [InlineData("orvano://databases/default/schema?x=1")]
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
        Assert.Equal(["orvano://project/config", "orvano://databases", "orvano://events"], McpResources.Fixed(["database.read"]).Select(e => e.Uri));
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
              "cache": "redis://:made@up@cache:6379/0",
              "short": "redis://:pw@db",
              "query": "https://api.example:8443?contact=alice@example.com",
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
        Assert.Equal("redis://:[redacted]@db", node["short"]!.GetValue<string>());
        Assert.Equal("redis://:[redacted]@cache:6379/0", node["cache"]!.GetValue<string>());
        Assert.Equal("https://api.example:8443?contact=alice@example.com", node["query"]!.GetValue<string>());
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

    // covers: AC-4 (spec 0075, AC-27)
    [Fact]
    public void The_config_document_is_the_orvano_json_export_lists_the_rest_and_fits_the_cap()
    {
        var plan = McpConfigDocument.Plan("prj_01jbz8x6f6m9q4w3e2r1t0y9u8");
        Assert.Equal(["project", .. ConfigSections.All], plan.Select(p => p.Name));
        Assert.Equal("/v1/projects/prj_01jbz8x6f6m9q4w3e2r1t0y9u8", plan[0].Path);
        McpConfigSection Section(string name) => plan.Single(p => p.Name == name);

        var big = new string('x', 5_000);
        var template = JsonNode.Parse("""{"key":"welcome","name":"Welcome","description":null,"subject":"Hi ork_0123456789ABCDEFGHJKMNPQ","text":"Hello","html":null,"variables":["name"]}""")!.AsObject();
        var templateEntry = JsonNode.Parse("""{"key":"welcome","name":"Welcome"}""")!.AsObject();
        Assert.Equal(("template.get", "/v1/templates/welcome"), McpConfigDocument.EntryRead(ConfigSections.Templates, templateEntry));
        var function = JsonNode.Parse("""{"name":"hello","runtime":"node22","timeout_ms":1000,"memory_mb":128,"concurrency":1,"invoke":[]}""")!.AsObject();
        Assert.Equal(("function_trigger.list", "/v1/functions/hello/triggers"), McpConfigDocument.EntryRead(ConfigSections.Functions, function));
        Assert.Null(McpConfigDocument.EntryRead(ConfigSections.Buckets, function));
        var withTriggers = McpConfigDocument.Complete(ConfigSections.Functions, function,
            JsonNode.Parse("""{"data":[{"id":"ftr_1","kind":"cron","cron":"0 * * * *","time_zone":"UTC","description":null,"enabled":true}]}""")!.AsObject());

        var reads = new List<McpConfigRead>
        {
            new(Section("project"), JsonNode.Parse("""{"id":"prj_1","organization_id":"org_1","name":"recipes","created_at":"2026-01-01T00:00:00Z","updated_at":"x"}""")!.AsObject(), null),
            new(Section(ConfigSections.SignInMethods), null, "auth.scope_required"),
            new(Section(ConfigSections.Security), null, "auth.forbidden"),
            new(Section(ConfigSections.Buckets), JsonNode.Parse("""{"data":[{"id":"bkt_1","name":"photos","public":false,"max_file_size":1,"allowed_mime_types":[],"rules":{"read":[],"create":[],"update":[],"delete":[]},"created_at":"x"}],"next_cursor":"c"}""")!.AsObject(), null),
            new(Section(ConfigSections.Databases), JsonNode.Parse("""{"data":[{"id":"prj_1","name":"default","type":"postgres","default":true,"table_count":2,"created_at":"x"},{"id":"dbs_1","name":"analytics","type":"postgres","default":false,"table_count":0,"created_at":"x"}],"next_cursor":null}""")!.AsObject(), null),
            new(Section(ConfigSections.Database), JsonNode.Parse("""{"data":[],"next_cursor":null}""")!.AsObject(), null),
            new(Section(ConfigSections.Rooms), null, McpConfigDocument.TooLarge),
            new(Section(ConfigSections.Topics), JsonNode.Parse($$"""{"data":[{"id":"top_1","key":"news","name":"{{big}}","description":null,"self_service":true,"subscriber_count":3}],"next_cursor":null}""")!.AsObject(), null),
            new(Section(ConfigSections.Templates), new JsonObject { ["data"] = new JsonArray(McpConfigDocument.Complete(ConfigSections.Templates, templateEntry, template)) }, null),
            new(Section(ConfigSections.Functions), new JsonObject { ["data"] = new JsonArray(withTriggers) }, null),
            new(Section(ConfigSections.Secrets), JsonNode.Parse("""{"data":[{"name":"STRIPE_KEY","created_at":"x"}],"next_cursor":null}""")!.AsObject(), null),
            new(Section(ConfigSections.Webhooks), JsonNode.Parse("""{"data":[{"id":"whk_1","url":"https://hooks.example.com/t/secret?k=v","events":["*"],"description":"d","enabled":true,"secret_rotated_at":null}],"next_cursor":null}""")!.AsObject(), null),
        };

        var whole = McpConfigDocument.Build(reads, 1_000_000);
        Assert.Equal("orvano.config/1", whole["format"]!.GetValue<string>());
        Assert.Equal("""{"id":"prj_1","name":"recipes","created_at":"2026-01-01T00:00:00Z"}""", whole["project"]!.ToJsonString());
        var config = whole["config"]!;
        Assert.Equal(1, config["version"]!.GetValue<int>());
        Assert.Null(config["auth"]);
        Assert.Equal("""{"migrations":"orvano/migrations"}""", config["database"]!.ToJsonString());

        // Spec 0094, AC-23: the database list is read too, and the section leaves default out.
        Assert.Equal(("project_database.list", "/v1/db/databases?limit=100", "database.read"),
            (Section(ConfigSections.Databases).Operation, Section(ConfigSections.Databases).Path, Section(ConfigSections.Databases).Scope));
        Assert.Null(McpConfigDocument.EntryRead(ConfigSections.Databases, function));
        Assert.Equal("""[{"name":"analytics","type":"postgres"}]""", config["databases"]!.ToJsonString());
        Assert.Equal("""{"max_file_size":1,"allowed_mime_types":[],"public":false,"rules":{"read":[],"create":[],"update":[],"delete":[]}}""",
            config["storage"]!["buckets"]!["photos"]!.ToJsonString());
        Assert.Equal("""["STRIPE_KEY"]""", config["secrets"]!.ToJsonString());
        Assert.Equal("https://hooks.example.com/…", config["webhooks"]![0]!["url"]!.GetValue<string>());
        Assert.Equal("Hi ork_[redacted]", config["email"]!["templates"]!["welcome"]!["subject"]!.GetValue<string>());
        Assert.Equal("cron", config["functions"]!["hello"]!["triggers"]![0]!["kind"]!.GetValue<string>());
        Assert.Equal(
            """[{"section":"auth.sign_in_methods","code":"auth.scope_required","scope":"auth.read"},{"section":"auth.security","code":"auth.forbidden"},{"section":"realtime.rooms","code":"too_large"}]""",
            whole["omitted"]!.ToJsonString());

        // The same answers export to the same config pull writes, apart from the cut webhook URL.
        var direct = ConfigExport.Build(new ConfigAnswers { Secrets = [JsonNode.Parse("""{"name":"STRIPE_KEY"}""")!.AsObject()] }).Document;
        Assert.Equal(direct["secrets"]!.ToJsonString(), config["secrets"]!.ToJsonString());

        // Over the cap, config sections leave from the end until it fits; the project stays.
        var small = McpConfigDocument.Build(reads, 3_000);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(small.ToJsonString()) <= 3_000);
        Assert.NotNull(small["project"]);
        Assert.Null(small["config"]!["email"]);
        Assert.Null(small["config"]!["webhooks"]);
        Assert.Contains(small["omitted"]!.AsArray(), o => o!["section"]!.GetValue<string>() == "email.topics" && o["code"]!.GetValue<string>() == "too_large");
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
        Assert.StartsWith("Build a Flutter app on this Orvano project.\n\nWork in this order:\n1. Read the skill orvano-quickstart with get_skill, and the skill for each part you build.\n2. Read the resource orvano://project/config", text, StringComparison.Ordinal);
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
        Assert.Contains("describe_schema (it needs the scope database.read)", debugText, StringComparison.Ordinal);

        Assert.True(McpPrompts.Check(McpPrompts.DesignSchema, new Dictionary<string, string> { ["idea"] = "Recipes with photos." }, out var design, out _));
        Assert.StartsWith("Design the database tables for this idea: Recipes with photos.\n\nSteps:\n1. Read the resource orvano://databases", McpPrompts.Render(McpPrompts.DesignSchema, design, ["database.read", "database.write"]), StringComparison.Ordinal);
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
