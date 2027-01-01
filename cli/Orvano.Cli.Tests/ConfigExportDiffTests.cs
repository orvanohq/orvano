using System.Text.Json.Nodes;
using Orvano.Cli.Commands.Config;
using Orvano.Cli.Core;
using Orvano.Wire.Config;

namespace Orvano.Cli.Tests;

/// <summary>
/// <c>ConfigExport.Build</c> against the shared fixture (spec 0075, AC-6; the console port pins the same files) and
/// <c>ConfigDiff</c> over hand built states (AC-2, AC-7).
/// </summary>
public sealed class ConfigExportDiffTests
{
    private static string Folder => Path.Combine(ConfigFileTests.RepoRoot(), "tools", "fixtures", "config", "export");

    private static IReadOnlyList<JsonObject>? List(JsonObject answers, string key) =>
        answers[key] is JsonArray list ? [.. list.OfType<JsonObject>()] : null;

    internal static ConfigAnswers Answers(JsonObject json) => new()
    {
        SignInMethods = json["sign_in_methods"] as JsonObject,
        Security = json["security"] as JsonObject,
        OAuthProviders = List(json, "oauth_providers"),
        Platforms = List(json, "platforms"),
        Buckets = List(json, "buckets"),
        Databases = List(json, "databases"),
        Database = json["database"]?.GetValue<bool>() ?? false,
        Rooms = List(json, "rooms"),
        Topics = List(json, "topics"),
        Templates = List(json, "templates"),
        Functions = List(json, "functions"),
        Secrets = List(json, "secrets"),
        Webhooks = List(json, "webhooks"),
    };

    private static ConfigExportResult Export() =>
        ConfigExport.Build(Answers(JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, "answers.json")))!.AsObject()));

    [Fact]
    public void The_export_of_the_fixture_answers_is_the_expected_bytes()
    {
        var result = Export();
        Assert.Equal(File.ReadAllText(Path.Combine(Folder, "expected.json")), ConfigExport.Write(result.Document));
        Assert.Equal(JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, "expected-env.json")))!.AsArray().Select(n => n!.GetValue<string>()), result.Env);
        Assert.DoesNotContain("abc123", ConfigExport.Write(result.Document), StringComparison.Ordinal);
    }

    [Fact]
    public void The_export_is_the_same_for_answers_in_any_order_and_reads_cleanly()
    {
        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, "answers.json")))!.AsObject();
        foreach (var key in new[] { "platforms", "buckets", "rooms", "functions", "secrets", "webhooks", "oauth_providers" })
        {
            json[key] = new JsonArray([.. json[key]!.AsArray().Reverse().Select(n => n!.DeepClone())]);
        }

        var text = ConfigExport.Write(ConfigExport.Build(Answers(json)).Document);
        Assert.Equal(ConfigExport.Write(Export().Document), text);
        var root = Directory.CreateTempSubdirectory("orvano-export-").FullName;
        try
        {
            Assert.NotNull(ConfigFile.Parse(System.Text.Encoding.UTF8.GetBytes(text), root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void The_fixture_uses_every_property_an_export_can_write()
    {
        // Local only (spec 0075): an export never writes them.
        string[] never = ["/functions/*/source"];
        var missing = new List<string>();
        Compare(ConfigSchema.Root, [JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, "expected.json")))], "");
        Assert.Equal([], missing.Except(never));

        void Compare(JsonObject schema, IReadOnlyList<JsonNode?> values, string path)
        {
            if (schema["$ref"]?.GetValue<string>() is { } reference)
            {
                schema = reference.Split('/')[1..].Aggregate((JsonNode)ConfigSchema.Root, (node, part) => node[part]!).AsObject();
            }

            var objects = values.OfType<JsonObject>().ToList();
            foreach (var (name, property) in schema["properties"] as JsonObject ?? [])
            {
                var held = objects.Where(o => o.ContainsKey(name)).Select(o => o[name]).ToList();
                if (held.Count == 0)
                {
                    missing.Add($"{path}/{name}");
                }
                else
                {
                    Compare(property!.AsObject(), held, $"{path}/{name}");
                }
            }

            if (schema["additionalProperties"] is JsonObject entry)
            {
                Compare(entry, [.. objects.SelectMany(o => o).Select(p => p.Value)], $"{path}/*");
            }

            if (schema["items"] is JsonObject item)
            {
                Compare(item, [.. values.OfType<JsonArray>().SelectMany(a => a)], $"{path}[]");
            }
        }
    }

    // ---- ConfigDiff --------------------------------------------------------------------------------------------------

    private static DiffResult Diff(string file, ConfigAnswers answers, bool agent = false, Dictionary<string, string>? env = null) =>
        ConfigDiff.Diff(JsonNode.Parse(file)!.AsObject(),
            new ProjectState
            {
                Answers = answers,
                AppliedBy = answers.Database ? new Dictionary<string, IReadOnlyList<MigrationBody>> { ["default"] = [] } : null,
                Skipped = [],
            },
            new DiffOptions(agent, SetSecrets: false, DeployAll: false, n => env?.GetValueOrDefault(n), Path.GetTempPath()));

    private static JsonObject Obj(string json) => JsonNode.Parse(json)!.AsObject();

    private static JsonObject Bucket(string name, string extra = "") =>
        Obj($$"""{"name":"{{name}}","public":false,"max_file_size":52428800,"allowed_mime_types":["image/png","image/jpeg"],"rules":{"read":[],"create":[],"update":[],"delete":[]}{{extra}}}""");

    [Fact]
    public void An_unlisted_section_and_an_unlisted_field_are_left_alone()
    {
        var result = Diff("""{ "version": 1, "storage": { "buckets": { "a": { "public": false } } } }""",
            new ConfigAnswers { Buckets = [Bucket("a")], Topics = [Obj("""{"key":"news","name":"News","self_service":true}""")] });
        Assert.Empty(result.Changes);
        Assert.Contains(ConfigSections.Topics, result.Unmanaged);
        Assert.DoesNotContain(ConfigSections.Buckets, result.Unmanaged);
    }

    [Fact]
    public void A_set_compares_in_any_order_and_one_changed_field_is_one_update()
    {
        var result = Diff("""{ "version": 1, "storage": { "buckets": { "a": { "allowed_mime_types": ["image/jpeg", "image/png"], "max_file_size": 1048576 } } } }""",
            new ConfigAnswers { Buckets = [Bucket("a")] });
        var change = Assert.Single(result.Changes);
        Assert.Equal(ChangeAction.Update, change.Action);
        Assert.Equal(["max_file_size"], change.Fields.Select(f => f.Key));
        Assert.Equal("""{"max_file_size":1048576}""", change.Body!.ToJsonString());
    }

    [Fact]
    public void A_renamed_key_is_a_delete_and_a_create_and_the_delete_needs_its_confirmation()
    {
        var result = Diff("""{ "version": 1, "storage": { "buckets": { "pictures": {} } } }""", new ConfigAnswers { Buckets = [Bucket("photos")] });
        Assert.Equal(["create pictures", "delete photos"], result.Changes.Select(c => $"{c.Action} {c.Key}"));
        Assert.Equal("bucket:photos", result.Changes.Single(c => c.IsDelete).Confirm);
        Assert.Equal([1, 2], result.Changes.Select(c => c.Id));
    }

    [Fact]
    public void A_topic_delete_confirms_and_a_room_delete_does_not()
    {
        var result = Diff("""{ "version": 1, "realtime": { "rooms": {} }, "email": { "topics": {} } }""", new ConfigAnswers
        {
            Rooms = [Obj("""{"prefix":"chat","join":["users"],"send":["users"]}""")],
            Topics = [Obj("""{"key":"news","name":"News","description":null,"self_service":true}""")],
        });
        Assert.Equal("topic:news", result.Changes.Single(c => c.Section == ConfigSections.Topics).Confirm);
        Assert.Null(result.Changes.Single(c => c.Section == ConfigSections.Rooms).Confirm);
    }

    [Fact]
    public void Secret_names_report_missing_and_unlisted_and_change_nothing()
    {
        var result = Diff("""{ "version": 1, "secrets": ["A", "B"] }""", new ConfigAnswers { Secrets = [Obj("""{"name":"B"}"""), Obj("""{"name":"C"}""")] });
        Assert.Empty(result.Changes);
        Assert.Equal(["A"], result.MissingSecrets);
        Assert.Equal(["C"], result.UnlistedSecrets);
    }

    [Fact]
    public void A_webhook_matches_by_its_resolved_url_and_shows_only_its_variable()
    {
        const string Url = "https://hooks.example.com/x?token=abc123";
        var answers = new ConfigAnswers { Webhooks = [Obj($$"""{"id":"whk_1","url":"{{Url}}","events":["user.created"],"description":null,"enabled":true}""")] };
        var same = Diff("""{ "version": 1, "webhooks": [ { "url": { "env": "HOOK" }, "events": ["user.created"] } ] }""", answers, env: new() { ["HOOK"] = Url });
        Assert.Empty(same.Changes);

        var moved = Diff("""{ "version": 1, "webhooks": [ { "url": { "env": "HOOK" }, "events": ["user.created"] } ] }""", answers,
            env: new() { ["HOOK"] = "https://hooks.example.com/y?token=other" });
        Assert.Equal(["create env:HOOK", "delete https://hooks.example.com/x?redacted"], moved.Changes.Select(c => $"{c.Action} {c.Key}"));
        var shown = string.Join('\n', moved.Changes.Select(c => c.Line() + c.ToJson().ToJsonString()));
        Assert.DoesNotContain("abc123", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("token=other", shown, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "env": "A" }""", """{ "env": "B" }""")]
    [InlineData("""{ "env": "A" }""", "\"https://hooks.example.com/x\"")]
    public void Two_webhooks_that_name_one_url_are_refused_without_showing_it(string first, string second)
    {
        const string Url = "https://hooks.example.com/x";
        var file = $$"""{ "version": 1, "webhooks": [ { "url": "https://hooks.example.com/z", "events": ["user.created"] }, { "url": {{first}}, "events": ["user.created"] }, { "url": {{second}}, "events": ["user.deleted"] } ] }""";

        var error = Assert.Throws<CliException>(() => Diff(file, new ConfigAnswers { Webhooks = [] }, env: new() { ["A"] = Url, ["B"] = Url }));

        Assert.Equal("cli.orvano_json_invalid", error.Code);
        var problem = Assert.Single(error.Errors);
        Assert.Equal("webhooks[2].url", problem.Field);
        Assert.Contains("webhooks[1]", problem.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(Url, error.Detail + error.Hint + problem.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Changes_run_in_the_format_order_with_deletes_last_in_reverse()
    {
        var result = Diff("""{ "version": 1, "storage": { "buckets": { "new": {} } }, "realtime": { "rooms": { "r": { "join": ["users"] } } }, "email": { "topics": {} } }""",
            new ConfigAnswers { Buckets = [Bucket("old")], Rooms = [], Topics = [Obj("""{"key":"news","name":"News","self_service":true}""")] });
        Assert.Equal(["create storage.buckets", "create realtime.rooms", "delete email.topics", "delete storage.buckets"],
            result.Changes.Select(c => $"{c.Action} {c.Section}"));
    }
}
