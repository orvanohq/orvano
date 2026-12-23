using System.Text.Json.Nodes;
using Orvano.SdkGen.Model;
using static Orvano.SdkGen.Tests.TestContract;

namespace Orvano.SdkGen.Tests;

/// <summary>Casing, the walker name and every collision the generator refuses (spec 0015, AC-5).</summary>
public sealed class NamingTests
{
    private const string GetPartPath = "/v1/widgets/{widget_id}/parts/{part_id}";
    private const string GetPartPointer = "/paths/~1v1~1widgets~1{widget_id}~1parts~1{part_id}/get";

    [Theory]
    [InlineData("api_key", "apiKey", "ApiKey")]
    [InlineData("audit_events", "auditEvents", "AuditEvents")]
    [InlineData("get_current", "getCurrent", "GetCurrent")]
    [InlineData("list", "list", "List")]
    [InlineData("auth.required", "authRequired", "AuthRequired")]
    public void Casing_follows_the_words_and_renames_nothing(string name, string camel, string pascal)
    {
        Assert.Equal(camel, Naming.Camel(name));
        Assert.Equal(pascal, Naming.Pascal(name));
    }

    [Theory]
    [InlineData("ProjectBody", "Project")]
    [InlineData("Body", "Body")]
    [InlineData("CreateProjectRequest", "CreateProjectRequest")]
    public void A_trailing_Body_is_dropped(string schema, string model)
    {
        Assert.Equal(model, Naming.ModelName(schema));
    }

    [Theory]
    [InlineData("Orvano-Invitation-Token", "invitation_token")]
    [InlineData("X-Trace", "x_trace")]
    public void A_header_name_drops_the_Orvano_prefix(string header, string name)
    {
        Assert.Equal(name, Naming.HeaderName(header));
    }

    [Fact]
    public void Real_service_and_method_names_keep_the_hint()
    {
        var text = string.Concat(Produce(ReadReal(), fixture: false).SelectMany(s => s.Files.Values));

        Assert.Contains("apiKey", text, StringComparison.Ordinal);
        Assert.Contains("auditEvents", text, StringComparison.Ordinal);
        Assert.Contains("getCurrent(", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_cursor_list_gets_a_walker_named_with_All()
    {
        var files = Produce(ReadFixture(), fixture: true).SelectMany(s => s.Files).ToDictionary(f => f.Key, f => f.Value);

        Assert.Contains("listAll(", files["sdks/ts/orvano/test/fixture/generated/client/services/widget.ts"], StringComparison.Ordinal);
        Assert.Contains("Stream<Widget> listAll(", files["sdks/dart/orvano/test/fixture/generated/client/services/widget.dart"], StringComparison.Ordinal);
    }

    [Fact]
    public void A_method_that_collides_with_a_walker_stops_the_run()
    {
        var problems = ProduceChanged(d => RenameMethod(d, "list_all"));

        HasProblem(problems, GetPartPointer + "/x-orvano-sdk/method",
            "the method of widget.list_all and the walker of widget.list are both named listAll in Widget");
    }

    [Fact]
    public void A_server_method_that_collides_with_a_client_method_stops_the_run()
    {
        var problems = ProduceChanged(d =>
        {
            var delete = Operation(d, "/v1/widgets/{widget_id}", "delete");
            delete["operationId"] = "widget.list_all";
            delete["x-orvano-sdk"]!["method"] = "list_all";
        });

        HasProblem(problems, "/paths/~1v1~1widgets~1{widget_id}/delete/x-orvano-sdk/method",
            "the method of widget.list_all and the walker of widget.list are both named listAll in Widget");
    }

    [Fact]
    public void The_method_name_dryRun_is_reserved()
    {
        var problems = ProduceChanged(d => RenameMethod(d, "dry_run"));

        HasProblem(problems, GetPartPointer + "/x-orvano-sdk/method", "reserved for the dry run view");
    }

    [Fact]
    public void A_TypeScript_reserved_method_name_stops_the_run()
    {
        var problems = ProduceChanged(d => RenameMethod(d, "constructor"));

        HasProblem(problems, GetPartPointer + "/x-orvano-sdk/method", "is a reserved word in TypeScript");
    }

    [Fact]
    public void A_Dart_reserved_method_name_stops_the_run()
    {
        var problems = ProduceChanged(d => RenameMethod(d, "hash_code"));

        HasProblem(problems, GetPartPointer + "/x-orvano-sdk/method", "is a reserved word in Dart");
        Assert.DoesNotContain(problems, p => p.Message.Contains("TypeScript", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("session", "session")]
    [InlineData("close", "close")]
    [InlineData("endpoint", "endpoint")]
    [InlineData("project", "project")]
    [InlineData("hash_code", "hashCode")]
    [InlineData("to_string", "toString")]
    public void A_group_named_like_a_member_of_the_Dart_client_stops_the_run(string group, string member)
    {
        var problems = ProduceChanged(d => Rename(d, GetPartPath, "get", group, "get_part"));

        HasProblem(problems, GetPartPointer + "/x-orvano-sdk/group", $"gives the Dart member {member}, which the client class already has");
        Assert.DoesNotContain(problems, p => p.Message.Contains("TypeScript", StringComparison.Ordinal));
    }

    [Fact]
    public void A_body_field_named_abortTrigger_stops_the_run()
    {
        var problems = ProduceChanged(d =>
        {
            var properties = d["components"]!["schemas"]!["CreateWidgetRequest"]!["properties"]!.AsObject();
            properties["abort_trigger"] = new JsonObject { ["type"] = "string" };
        });

        HasProblem(problems, "/paths/~1v1~1widgets/post", "the abort trigger and the body field abort_trigger of widget.create are both named abortTrigger in Dart");
    }

    [Theory]
    [InlineData("AuthStateBody", "AuthState")]
    [InlineData("OrvanoException", "OrvanoException")]
    [InlineData("SessionStorage", "SessionStorage")]
    public void A_schema_named_like_a_hand_written_Dart_type_stops_the_run(string schema, string type)
    {
        var problems = ProduceChanged(d => RenameSchema(d, "Owner", schema));

        HasProblem(problems, $"/components/schemas/{schema}", $"gives the Dart type {type}, which the hand written core owns");
    }

    [Fact]
    public void Every_Dart_method_and_walker_takes_an_abort_trigger()
    {
        var files = Produce(ReadFixture(), fixture: true).SelectMany(s => s.Files).ToDictionary(f => f.Key, f => f.Value);
        var widget = files["sdks/dart/orvano/test/fixture/generated/client/services/widget.dart"];

        Assert.Contains("abortTrigger: abortTrigger, cursor: cursor)", widget, StringComparison.Ordinal);
        Assert.Equal(
            widget.Split("ApiCall(").Length - 1,
            widget.Split("        abortTrigger: abortTrigger,").Length - 1);
        Assert.Contains("base class ClientServices", files["sdks/dart/orvano/test/fixture/generated/client/client.dart"], StringComparison.Ordinal);
    }

    [Fact]
    public void Two_groups_with_one_service_name_stop_the_run()
    {
        var problems = ProduceChanged(d =>
        {
            Rename(d, "/v1/gauge", "get", "widget_2", "read");
            Rename(d, "/v1/gadgets/{gadget_id}", "get", "widget2", "get");
        });

        HasProblem(problems, "/paths/~1v1~1gadgets~1{gadget_id}/get/x-orvano-sdk/group", "both give the service Widget2Service");
    }

    [Fact]
    public void A_schema_that_becomes_a_reserved_type_name_stops_the_run()
    {
        var problems = ProduceChanged(d => RenameSchema(d, "Owner", "PageBody"));

        HasProblem(problems, "/components/schemas/PageBody", "gives the type Page, which is reserved");
    }

    [Fact]
    public void Two_schemas_with_one_model_name_stop_the_run()
    {
        var problems = ProduceChanged(d => RenameSchema(d, "Owner", "DimensionsBody"));

        Assert.Contains(problems, p => p.Message.Contains("gives the type Dimensions, which is also the schema", StringComparison.Ordinal));
    }

    [Fact]
    public void A_schema_named_like_a_service_stops_the_run()
    {
        var problems = ProduceChanged(d => RenameSchema(d, "Owner", "WidgetService"));

        HasProblem(problems, "/components/schemas/WidgetService", "which is also the service of the group widget");
    }

    private static IReadOnlyList<Output.FileSet> Produce(Contract.ContractSet contract, bool fixture)
    {
        var (sets, problems) = GenerateCommand.Produce(contract, "contract", fixture, [], TestContract.Map(fixture), referenceText: TestContract.PageMap(fixture));
        Assert.Empty(problems);
        return sets;
    }

    private static void RenameMethod(JsonObject document, string method) => Rename(document, GetPartPath, "get", "widget", method);

    private static void Rename(JsonObject document, string path, string httpMethod, string group, string method)
    {
        var operation = Operation(document, path, httpMethod);
        operation["operationId"] = $"{group}.{method}";
        operation["x-orvano-sdk"]!["group"] = group;
        operation["x-orvano-sdk"]!["method"] = method;
    }

    /// <summary>Renames a schema and every <c>$ref</c> to it.</summary>
    private static void RenameSchema(JsonObject document, string from, string to)
    {
        var text = document.ToJsonString().Replace($"\"#/components/schemas/{from}\"", $"\"#/components/schemas/{to}\"", StringComparison.Ordinal);
        var renamed = JsonNode.Parse(text)!.AsObject();
        var schemas = renamed["components"]!["schemas"]!.AsObject();
        var schema = schemas[from]!;
        schemas.Remove(from);
        schemas[to] = schema;
        document.Clear();
        foreach (var (key, value) in renamed.ToList())
        {
            renamed.Remove(key);
            document[key] = value;
        }
    }
}
