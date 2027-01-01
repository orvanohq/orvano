using System.Text;
using System.Text.Json.Nodes;
using Orvano.Cli.Commands.Config;
using Orvano.Cli.Core;
using Orvano.Wire.Config;
using Orvano.Wire.Functions;

namespace Orvano.Cli.Tests;

/// <summary><c>orvano.json</c>: the reader, the schema it checks against and the fixtures (spec 0075, AC-1, AC-3, AC-4).</summary>
public sealed class ConfigFileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "orvano-config-tests", Guid.NewGuid().ToString("N"));

    public ConfigFileTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    internal static string RepoRoot()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Orvano.slnx")))
        {
            root = Path.GetDirectoryName(root)!;
        }

        return root;
    }

    private static string Fixtures(string kind) => Path.Combine(RepoRoot(), "tools", "fixtures", "config", kind);

    public static TheoryData<string> Valid() => [.. Directory.EnumerateFiles(Fixtures("valid"), "*.json").Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)];

    public static TheoryData<string> Invalid() => [.. Directory.EnumerateFiles(Fixtures("invalid"), "*.json").Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)];

    private static CliException Refusal(byte[] bytes, string root) => Assert.Throws<CliException>(() => ConfigFile.Parse(bytes, root));

    [Fact]
    public void The_schema_uses_only_the_keywords_the_reader_implements()
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        void Walk(JsonNode? node, bool inProperties)
        {
            switch (node)
            {
                case JsonObject obj:
                    foreach (var (key, child) in obj)
                    {
                        if (!inProperties)
                        {
                            used.Add(key);
                        }

                        Walk(child, !inProperties && key is "properties" or "$defs");
                    }

                    break;
                case JsonArray array:
                    foreach (var child in array)
                    {
                        Walk(child, false);
                    }

                    break;
            }
        }

        Walk(ConfigSchema.Root, false);
        Assert.Equal([], used.Where(k => !ConfigSchema.Keywords.Contains(k)).Order(StringComparer.Ordinal));
        Assert.Equal(ConfigSchema.Id, ConfigSchema.Root["$id"]!.GetValue<string>());
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", ConfigSchema.Root["$schema"]!.GetValue<string>());
    }

    [Fact]
    public void Every_object_in_the_schema_is_closed_and_every_property_is_described()
    {
        var open = new List<string>();
        void Walk(JsonNode? node, string path)
        {
            if (node is not JsonObject obj)
            {
                return;
            }

            if (obj["type"] is JsonValue type && type.GetValue<string>() == "object" && !obj.ContainsKey("additionalProperties"))
            {
                open.Add(path);
            }

            if (obj["properties"] is JsonObject properties)
            {
                foreach (var (name, property) in properties)
                {
                    if (property is JsonObject p && !p.ContainsKey("description") && !p.ContainsKey("$ref"))
                    {
                        open.Add($"{path}.{name} (no description)");
                    }

                    Walk(property, $"{path}.{name}");
                }
            }

            foreach (var key in new[] { "items", "additionalProperties" })
            {
                Walk(obj[key], $"{path}/{key}");
            }

            foreach (var (name, def) in obj["$defs"] as JsonObject ?? [])
            {
                Walk(def, $"$defs.{name}");
            }

            foreach (var option in obj["oneOf"] as JsonArray ?? [])
            {
                Walk(option, $"{path}/oneOf");
            }
        }

        Walk(ConfigSchema.Root, "");
        Assert.Empty(open);
    }

    [Fact]
    public void The_schema_runtimes_equal_the_function_runtimes()
    {
        var runtimes = ConfigSchema.Root["properties"]!["functions"]!["additionalProperties"]!["properties"]!["runtime"]!["enum"]!.AsArray()
            .Select(r => r!.GetValue<string>());
        Assert.Equal(FunctionRuntimes.All.Select(r => r.Id).Order(StringComparer.Ordinal), runtimes.Order(StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Valid))]
    public void A_valid_fixture_reads_cleanly(string file)
    {
        Directory.CreateDirectory(Path.Combine(_root, "functions", "hello"));
        var document = ConfigFile.Parse(File.ReadAllBytes(Path.Combine(Fixtures("valid"), file)), _root);
        Assert.Equal(1, document["version"]!.GetValue<int>());
    }

    [Theory]
    [MemberData(nameof(Invalid))]
    public void An_invalid_fixture_is_refused_at_its_paths(string file)
    {
        var expected = File.ReadAllLines(Path.Combine(Fixtures("invalid"), Path.ChangeExtension(file, ".expect")));
        var error = Refusal(File.ReadAllBytes(Path.Combine(Fixtures("invalid"), file)), _root);

        Assert.Equal("cli.orvano_json_invalid", error.Code);
        Assert.Equal(ExitCodes.Usage, error.ExitCode);
        foreach (var path in expected)
        {
            Assert.Contains(error.Errors, e => e.Field == path);
        }
    }

    [Fact]
    public void The_docs_sample_reads_cleanly()
    {
        var sample = Path.Combine(RepoRoot(), "website", "samples", "cli", "config", "orvano.json");
        Directory.CreateDirectory(Path.Combine(_root, "functions", "hello"));
        var document = ConfigFile.Parse(File.ReadAllBytes(sample), _root);
        Assert.Equal(ConfigSchema.Id, document["$schema"]!.GetValue<string>());
    }

    [Fact]
    public void A_secret_is_refused_without_its_value_and_every_problem_is_reported_at_once()
    {
        const string Key = "ork_ABCDEFGHJKMNPQRSTVWXYZ0123456789";
        var bytes = Encoding.UTF8.GetBytes($$"""
            { "version": 1, "secrets": ["{{Key}}"], "storage": { "buckets": { "a": { "public": "yes" } } }, "extra": 1 }
            """);
        var error = Refusal(bytes, _root);

        Assert.Equal(3, error.Errors.Count);
        Assert.Contains(error.Errors, e => e.Field == "extra");
        Assert.Contains(error.Errors, e => e.Field == "storage.buckets.a.public" && e.Detail == "must be true or false.");
        Assert.Contains(error.Errors, e => e.Field == "secrets[0]");
        Assert.DoesNotContain(Key, string.Join(' ', error.Errors.Select(e => e.Detail)) + error.Detail + error.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public void An_env_shaped_field_names_the_rule_and_a_string_secret_is_refused()
    {
        var bytes = Encoding.UTF8.GetBytes("""{ "version": 1, "auth": { "oauth_providers": { "google": { "client_secret": "s3cret" } } } }""");
        var error = Refusal(bytes, _root);
        var line = Assert.Single(error.Errors);
        Assert.Equal("auth.oauth_providers.google.client_secret", line.Field);
        Assert.Contains("environment variable", line.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Comments_trailing_commas_and_large_files_are_refused()
    {
        Assert.Equal("cli.orvano_json_invalid", Refusal(Encoding.UTF8.GetBytes("{ \"version\": 1, // no\n }"), _root).Code);
        Assert.Equal("cli.orvano_json_invalid", Refusal(Encoding.UTF8.GetBytes("{ \"version\": 1, }"), _root).Code);
        var large = Refusal(new byte[ConfigFile.MaxBytes + 1], _root);
        Assert.Equal("too_large", Assert.Single(large.Errors).Code);
    }

    [Fact]
    public void A_source_link_that_leaves_the_root_is_refused()
    {
        var outside = Path.Combine(Path.GetTempPath(), "orvano-config-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_root, "linked"), outside);
            var bytes = Encoding.UTF8.GetBytes("""{ "version": 1, "functions": { "f": { "runtime": "node22", "source": "linked" } } }""");
            Assert.Equal("functions.f.source", Assert.Single(Refusal(bytes, _root).Errors).Field);

            File.WriteAllText(Path.Combine(_root, "file.txt"), "x");
            bytes = Encoding.UTF8.GetBytes("""{ "version": 1, "functions": { "f": { "runtime": "node22", "source": "file.txt" } } }""");
            Assert.Equal("functions.f.source", Assert.Single(Refusal(bytes, _root).Errors).Field);
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void A_source_under_a_linked_folder_is_taken_only_when_it_stays_in_the_root()
    {
        var outside = Path.Combine(Path.GetTempPath(), "orvano-config-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(outside, "worker"));
        Directory.CreateDirectory(Path.Combine(_root, "code", "worker"));
        Directory.CreateDirectory(Path.Combine(_root, "deep", "code"));
        try
        {
            // A parent of the source is the link, directly, through a second link, and through a .. after a link.
            Directory.CreateSymbolicLink(Path.Combine(_root, "functions"), outside);
            Directory.CreateSymbolicLink(Path.Combine(_root, "again"), "functions");
            Directory.CreateSymbolicLink(Path.Combine(_root, "up"), Path.Combine("functions", "..", Path.GetFileName(outside)));
            Assert.Null(ConfigFile.SourceFolder(_root, "functions/worker"));
            Assert.Null(ConfigFile.SourceFolder(_root, "again/worker"));
            Assert.Null(ConfigFile.SourceFolder(_root, "up/worker"));
            Assert.Null(ConfigFile.SourceFolder(_root, "functions/not-there"));

            // Links that go round name no folder at all.
            Directory.CreateSymbolicLink(Path.Combine(_root, "one"), "two");
            Directory.CreateSymbolicLink(Path.Combine(_root, "two"), "one");
            Assert.Null(ConfigFile.SourceFolder(_root, "one/worker"));

            // A link that stays inside the root is fine, relative or absolute.
            Directory.CreateSymbolicLink(Path.Combine(_root, "inside"), "code");
            Directory.CreateSymbolicLink(Path.Combine(_root, "deep", "back"), Path.Combine("..", "code"));
            Directory.CreateSymbolicLink(Path.Combine(_root, "absolute"), Path.Combine(_root, "code"));
            Assert.NotNull(ConfigFile.SourceFolder(_root, "inside/worker"));
            Assert.NotNull(ConfigFile.SourceFolder(_root, "deep/back/worker"));
            Assert.NotNull(ConfigFile.SourceFolder(_root, "absolute/worker"));
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void A_source_link_inside_a_project_reached_through_a_link_is_taken()
    {
        var real = Path.Combine(_root, "real");
        Directory.CreateDirectory(Path.Combine(real, "project", "code", "worker"));
        Directory.CreateSymbolicLink(Path.Combine(_root, "linked"), real);

        // The link names the folder by its real path, while the project is reached through the linked parent.
        Directory.CreateSymbolicLink(Path.Combine(real, "project", "worker"), Path.Combine(real, "project", "code", "worker"));
        Assert.NotNull(ConfigFile.SourceFolder(Path.Combine(_root, "linked", "project"), "worker"));

        // A folder beside the project whose name starts with the project's is still outside.
        Directory.CreateDirectory(Path.Combine(real, "project-other"));
        Directory.CreateSymbolicLink(Path.Combine(real, "project", "other"), Path.Combine(real, "project-other"));
        Assert.Null(ConfigFile.SourceFolder(Path.Combine(_root, "linked", "project"), "other"));
    }

    [Fact]
    public void A_path_names_a_key_that_is_not_plain_in_brackets()
    {
        Assert.Equal("realtime.rooms[\"chat.team\"]", ConfigSchema.Child("realtime.rooms", "chat.team"));
        Assert.Equal("realtime.rooms[\"*\"]", ConfigSchema.Child("realtime.rooms", "*"));
        Assert.Equal("webhooks[2]", ConfigSchema.Index("webhooks", 2));
    }

    [Fact]
    public void A_url_is_shown_cut()
    {
        Assert.Equal("https://hooks.example.com/x?redacted", ConfigSecrets.ShowUrl("https://user:pw@hooks.example.com/x?token=abc"));
        Assert.Equal("http://localhost:8080/a", ConfigSecrets.ShowUrl("http://localhost:8080/a"));
        Assert.True(ConfigSecrets.NeedsEnv("https://a.example.com/x?t=1"));
        Assert.False(ConfigSecrets.NeedsEnv("https://a.example.com/x"));
    }
}
