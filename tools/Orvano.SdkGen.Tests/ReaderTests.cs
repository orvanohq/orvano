using System.Text.Json.Nodes;
using Orvano.SdkGen.Contract;
using static Orvano.SdkGen.Tests.TestContract;

namespace Orvano.SdkGen.Tests;

/// <summary>The strict reader (spec 0015, AC-14): what it accepts, and each construct and disagreement it refuses.</summary>
public sealed class ReaderTests
{
    private const string Widgets = "/v1/widgets";
    private const string Widget = "/v1/widgets/{widget_id}";
    private const string CreatePointer = "/paths/~1v1~1widgets/post";
    private const string ListPointer = "/paths/~1v1~1widgets/get";
    private const string Picture = "/v1/widgets/{widget_id}/picture";
    private const string AttachPointer = "/paths/~1v1~1widgets~1{widget_id}~1picture/post";
    private const string GetPicturePointer = "/paths/~1v1~1widgets~1{widget_id}~1picture/get";
    private const string FormPointer = AttachPointer + "/requestBody/content/multipart~1form-data";

    [Fact]
    public void Reader_accepts_every_operation_of_the_real_contract()
    {
        var contract = ReadReal();

        Assert.Equal(239, contract.Operations.Count);
        Assert.All(contract.Operations, o => Assert.Equal($"{o.Group}.{o.Method}", o.Id));
    }

    [Fact]
    public void Reader_accepts_the_fixture()
    {
        var contract = ReadFixture();

        Assert.Equal(15, contract.Operations.Count);
        Assert.Contains(contract.Operations, o => o.Surface == Surface.Management);
        Assert.Contains(contract.Operations, o => o.Response.Kind == ResponseKind.NoContent);
        Assert.Contains(contract.Operations, o => o.BodyKind == BodyKind.Form);
        Assert.Contains(contract.Operations, o => o.Response.Kind == ResponseKind.Binary);
    }

    [Fact]
    public void Reader_keeps_the_hint_and_the_header_facts()
    {
        var contract = ReadFixture();
        var create = contract.Operations.Single(o => o.Id == "widget.create");
        var reveal = contract.Operations.Single(o => o.Id == "gadget.reveal");
        var read = contract.Operations.Single(o => o.Id == "gauge.read");

        Assert.True(create.DryRun);
        Assert.True(create.IdempotencyKey);
        Assert.True(create.Authenticated);
        Assert.True(reveal.SecretResponse);
        Assert.False(read.Authenticated);
        Assert.Equal(ProjectScope.Required, contract.Operations.Single(o => o.Id == "gizmo.list").ProjectScope);
        Assert.Equal(ProjectScope.Optional, contract.Operations.Single(o => o.Id == "gadget.get").ProjectScope);
        Assert.Equal(ProjectScope.None, create.ProjectScope);
    }

    public static TheoryData<string, string> RefusedSchemaKeywords => new()
    {
        { "allOf", "[{\"$ref\": \"#/components/schemas/Owner\"}]" },
        { "anyOf", "[{\"$ref\": \"#/components/schemas/Owner\"}]" },
        { "not", "{\"type\": \"string\"}" },
        { "discriminator", "{\"propertyName\": \"kind\"}" },
    };

    [Theory]
    [MemberData(nameof(RefusedSchemaKeywords))]
    public void A_refused_schema_keyword_stops_the_run(string keyword, string value)
    {
        var problems = ReadChanged(d =>
        {
            var owner = Schema(d, "WidgetBody")["properties"]!["owner"]!.AsObject();
            owner.Clear();
            owner[keyword] = Parse(value);
        });

        HasProblem(problems, "/components/schemas/WidgetBody/properties/owner/" + keyword, $"{keyword} is not supported");
    }

    [Fact]
    public void An_inline_object_property_stops_the_run()
    {
        var problems = ReadChanged(d =>
            Schema(d, "WidgetBody")["properties"]!["owner"] = Parse("""{"type": "object", "properties": {"a": {"type": "string"}}}"""));

        HasProblem(problems, "/components/schemas/WidgetBody/properties/owner/type", "An inline object as a property is not supported");
    }

    [Fact]
    public void A_map_stops_the_run()
    {
        var problems = ReadChanged(d => Schema(d, "Owner")["additionalProperties"] = Parse("""{"type": "string"}"""));

        HasProblem(problems, "/components/schemas/Owner/additionalProperties", "");
    }

    [Fact]
    public void A_free_form_object_reads_as_a_map()
    {
        var contract = ReadFixture();

        Assert.IsType<MapSchema>(contract.Schemas["Reading"]);
        var record = contract.Operations.Single(o => o.Id == "gauge.record");
        Assert.Equal("Reading", record.BodySchema);
        Assert.Equal("Reading", record.Response.SchemaName);
    }

    [Fact]
    public void A_free_form_object_with_properties_stops_the_run()
    {
        var problems = ReadChanged(d => Schema(d, "Reading")["properties"] = Parse("""{"a": {"type": "string"}}"""));

        HasProblem(problems, "/components/schemas/Reading/additionalProperties", "additionalProperties must be false");
    }

    [Fact]
    public void An_unknown_key_on_a_property_stops_the_run()
    {
        var problems = ReadChanged(d => Schema(d, "WidgetBody")["properties"]!["name"]!["x-extra"] = true);

        HasProblem(problems, "/components/schemas/WidgetBody/properties/name/x-extra", "is not accepted");
    }

    [Fact]
    public void A_oneOf_that_is_not_null_and_one_ref_stops_the_run()
    {
        var problems = ReadChanged(d =>
            Schema(d, "WidgetBody")["properties"]!["owner"] = Parse(
                """{"oneOf": [{"$ref": "#/components/schemas/Owner"}, {"$ref": "#/components/schemas/Dimensions"}]}"""));

        HasProblem(problems, "/components/schemas/WidgetBody/properties/owner/oneOf", "oneOf is accepted only as exactly");
    }

    [Fact]
    public void A_ref_that_does_not_resolve_stops_the_run()
    {
        var problems = ReadChanged(d =>
            Schema(d, "WidgetBody")["properties"]!["owner"] = Parse("""{"$ref": "#/components/schemas/Nowhere"}"""));

        HasProblem(problems, "/components/schemas/WidgetBody/properties/owner/$ref", "does not resolve");
    }

    [Fact]
    public void Path_level_parameters_stop_the_run()
    {
        var problems = ReadChanged(d => d["paths"]![Widget]!["parameters"] = Parse("[]"));

        HasProblem(problems, "/paths/~1v1~1widgets~1{widget_id}/parameters", "Path level parameters are not supported");
    }

    [Fact]
    public void An_operation_without_a_hint_stops_the_run()
    {
        var problems = ReadChanged(d => Operation(d, Widgets, "post").Remove("x-orvano-sdk"));

        HasProblem(problems, CreatePointer + "/x-orvano-sdk", "no x-orvano-sdk hint");
    }

    [Fact]
    public void An_operation_ID_that_is_not_group_and_method_stops_the_run()
    {
        var problems = ReadChanged(d => Operation(d, Widgets, "post")["operationId"] = "widget.make");

        HasProblem(problems, CreatePointer + "/operationId", "must be widget.create");
    }

    [Fact]
    public void An_unknown_error_code_stops_the_run()
    {
        var problems = ReadChanged(d => Operation(d, Widgets, "post")["x-orvano-errors"] = Parse("""["widget.melted"]"""));

        HasProblem(problems, CreatePointer + "/x-orvano-errors/0", "widget.melted is not in errors.yaml");
    }

    [Fact]
    public void A_dry_run_hint_without_the_header_stops_the_run()
    {
        var problems = ReadChanged(d => Hint(d, Widgets, "get")["dry_run"] = true);

        HasProblem(problems, ListPointer + "/x-orvano-sdk/dry_run", "does not take the DryRun parameter");
    }

    [Fact]
    public void A_dry_run_header_without_the_hint_stops_the_run()
    {
        var problems = ReadChanged(d => Hint(d, Widgets, "post")["dry_run"] = false);

        HasProblem(problems, CreatePointer + "/x-orvano-sdk/dry_run", "takes the DryRun parameter");
    }

    [Fact]
    public void An_idempotency_hint_without_the_header_stops_the_run()
    {
        var problems = ReadChanged(d => Hint(d, Widgets, "get")["idempotency_key"] = true);

        HasProblem(problems, ListPointer + "/x-orvano-sdk/idempotency_key", "does not take the IdempotencyKey parameter");
    }

    [Fact]
    public void A_cursor_hint_without_the_cursor_parameter_stops_the_run()
    {
        var problems = ReadChanged(d => Hint(d, Widgets, "post")["pagination"] = "cursor");

        HasProblem(problems, CreatePointer + "/x-orvano-sdk/pagination", "does not take the Cursor parameter");
    }

    [Fact]
    public void A_cursor_list_without_a_page_answer_stops_the_run()
    {
        var problems = ReadChanged(d =>
            Operation(d, Widgets, "get")["responses"]!["200"]!["content"]!["application/json"]!["schema"] =
                Parse("""{"$ref": "#/components/schemas/WidgetBody"}"""));

        HasProblem(problems, ListPointer + "/responses", "must answer a schema whose name ends in Page");
    }

    [Fact]
    public void An_unknown_hint_value_stops_the_run()
    {
        var problems = ReadChanged(d => Hint(d, Widgets, "post")["surface"] = "admin");

        HasProblem(problems, CreatePointer + "/x-orvano-sdk/surface", "is admin, but must be client, server or management");
    }

    [Fact]
    public void Two_success_answers_stop_the_run()
    {
        var problems = ReadChanged(d =>
        {
            var responses = Operation(d, Widgets, "post")["responses"]!.AsObject();
            responses["200"] = responses["201"]!.DeepClone();
        });

        HasProblem(problems, CreatePointer + "/responses", "Two success answers are not supported");
    }

    [Fact]
    public void A_202_with_no_content_reads_like_a_204()
    {
        var problems = ReadChanged(d =>
        {
            var responses = Operation(d, Widget, "delete")["responses"]!.AsObject();
            responses["202"] = responses["204"]!.DeepClone();
            responses.Remove("204");
        });

        Assert.Empty(problems);
    }

    [Fact]
    public void A_202_with_content_stops_the_run()
    {
        var problems = ReadChanged(d =>
        {
            var responses = Operation(d, Widgets, "post")["responses"]!.AsObject();
            responses["202"] = responses["201"]!.DeepClone();
            responses.Remove("201");
        });

        HasProblem(problems, CreatePointer + "/responses/202/content", "A 202 answer has no content");
    }

    [Fact]
    public void Project_and_ProjectOptional_together_stop_the_run()
    {
        var problems = ReadChanged(d =>
            Operation(d, "/v1/gizmos", "get")["parameters"]!.AsArray().Add(Parse("""{"$ref": "#/components/parameters/ProjectOptional"}""")));

        HasProblem(problems, "/paths/~1v1~1gizmos/get/parameters", "Project or ProjectOptional, not both");
    }

    [Fact]
    public void A_path_parameter_missing_from_the_path_stops_the_run()
    {
        var problems = ReadChanged(d => d["paths"]!.AsObject()["/v1/widgets/{widget_id}/parts/{part_id}"]!["get"]!["parameters"]!
            .AsArray().RemoveAt(1));

        HasProblem(problems, "/paths/~1v1~1widgets~1{widget_id}~1parts~1{part_id}/get/parameters", "no path parameter part_id exists");
    }

    [Fact]
    public void Every_problem_of_one_run_is_listed()
    {
        var problems = ReadChanged(d =>
        {
            Operation(d, Widgets, "post")["x-orvano-errors"] = Parse("""["widget.melted"]""");
            Schema(d, "Owner")["allOf"] = Parse("[]");
            Hint(d, Widgets, "get")["dry_run"] = true;
        });

        Assert.True(problems.Count >= 3, string.Join(Environment.NewLine, problems));
        HasProblem(problems, CreatePointer + "/x-orvano-errors/0", "widget.melted");
        HasProblem(problems, "/components/schemas/Owner/allOf", "allOf");
        HasProblem(problems, ListPointer + "/x-orvano-sdk/dry_run", "DryRun");
    }

    [Fact]
    public void A_problem_names_the_file_and_the_pointer()
    {
        var problems = ReadChanged(d => Operation(d, Widgets, "post")["x-orvano-errors"] = Parse("""["widget.melted"]"""));

        Assert.Contains(problems, p => p.ToString() == "contract/openapi.json#/paths/~1v1~1widgets/post/x-orvano-errors/0: The error code widget.melted is not in errors.yaml.");
    }

    [Fact]
    public void A_reader_problem_writes_nothing()
    {
        var root = Directory.CreateTempSubdirectory("sdkgen-").FullName;
        try
        {
            var contract = Path.Combine(root, "contract");
            Directory.CreateDirectory(contract);
            var document = FixtureDocument();
            Schema(document, "Owner")["allOf"] = Parse("[]");
            File.WriteAllText(Path.Combine(contract, ContractReader.OpenApiFile), document.ToJsonString());
            File.WriteAllText(Path.Combine(contract, ContractReader.EventsFile), FixtureEvents);
            File.WriteAllText(Path.Combine(contract, ContractReader.ErrorsFile), FixtureErrors);
            var stderr = new StringWriter();

            var exit = GenerateCommand.Run(["generate", "--root", root], TextWriter.Null, stderr);

            Assert.Equal(1, exit);
            Assert.Contains("contract/openapi.json#/components/schemas/Owner/allOf", stderr.ToString(), StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(root, "sdks")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Text_that_is_not_JSON_is_a_problem()
    {
        var read = ContractReader.Read("{ nope", FixtureEvents, FixtureErrors);

        Assert.Null(read.Contract);
        Assert.Contains(read.Problems, p => p.Message.StartsWith("Not valid JSON", StringComparison.Ordinal));
    }

    [Fact]
    public void A_pointer_escapes_slash_and_tilde()
    {
        Assert.Equal("/paths/~1a~0b", ContractReader.Pointer("/paths", "/a~b"));
    }

    [Fact]
    public void A_property_schema_of_any_value_is_accepted()
    {
        var problems = ReadChanged(d => Schema(d, "WidgetBody")["properties"]!["metadata"] = new JsonObject());

        Assert.Empty(problems);
    }

    // ---- spec 0041: multipart form bodies and binary answers ----

    [Fact]
    public void A_form_body_reads_its_file_and_its_parts()
    {
        var contract = ReadFixture();

        var attach = contract.Operations.Single(o => o.Id == "widget.attach_picture");
        Assert.Equal(BodyKind.Form, attach.BodyKind);
        Assert.Equal("AttachPictureForm", attach.BodySchema);
        var form = Assert.IsType<ObjectSchema>(contract.Schemas["AttachPictureForm"]);
        var picture = form.Properties.Single(p => p.WireName == "picture");
        Assert.IsType<BinaryType>(picture.Type);
        Assert.True(picture.Required);
        Assert.Equal(BodyKind.Json, contract.Operations.Single(o => o.Id == "widget.create").BodyKind);
    }

    [Fact]
    public void A_binary_answer_reads_as_bytes()
    {
        var contract = ReadFixture();

        var download = contract.Operations.Single(o => o.Id == "widget.get_picture");
        Assert.Equal(ResponseKind.Binary, download.Response.Kind);
        Assert.Null(download.Response.SchemaName);
    }

    [Fact]
    public void A_form_beside_another_content_stops_the_run()
    {
        var problems = ReadChanged(d => Operation(d, Picture, "post")["requestBody"]!["content"]!["application/json"] =
            Parse("""{"schema": {"$ref": "#/components/schemas/Dimensions"}}"""));

        HasProblem(problems, AttachPointer + "/requestBody/content", "is the only content");
    }

    [Fact]
    public void An_inline_form_schema_stops_the_run()
    {
        var problems = ReadChanged(d => Operation(d, Picture, "post")["requestBody"]!["content"]!["multipart/form-data"]!["schema"] =
            Parse("""{"type": "object"}"""));

        HasProblem(problems, FormPointer + "/schema", "A form body must be a $ref");
    }

    [Fact]
    public void An_encoding_that_is_not_JSON_stops_the_run()
    {
        var problems = ReadChanged(d =>
            Operation(d, Picture, "post")["requestBody"]!["content"]!["multipart/form-data"]!["encoding"]!["dimensions"]!["contentType"] = "text/plain");

        HasProblem(problems, FormPointer + "/encoding/dimensions/contentType", "contentType must be application/json");
    }

    [Fact]
    public void An_encoding_of_a_text_part_stops_the_run()
    {
        var problems = ReadChanged(d =>
            Operation(d, Picture, "post")["requestBody"]!["content"]!["multipart/form-data"]!["encoding"]!["caption"] =
                Parse("""{"contentType": "application/json"}"""));

        HasProblem(problems, FormPointer + "/encoding/caption", "caption is not an object or map property of AttachPictureForm");
    }

    [Fact]
    public void An_object_part_without_its_encoding_stops_the_run()
    {
        var problems = ReadChanged(d =>
            Operation(d, Picture, "post")["requestBody"]!["content"]!["multipart/form-data"]!.AsObject().Remove("encoding"));

        HasProblem(problems, FormPointer + "/encoding", "The object property dimensions of AttachPictureForm needs an encoding");
    }

    [Fact]
    public void A_form_without_a_required_file_stops_the_run()
    {
        var problems = ReadChanged(d => Schema(d, "AttachPictureForm")["required"] = new JsonArray());

        HasProblem(problems, "/components/schemas/AttachPictureForm", "exactly one binary property, and it is required");
    }

    [Fact]
    public void A_form_with_two_files_stops_the_run()
    {
        var problems = ReadChanged(d => Schema(d, "AttachPictureForm")["properties"]!["caption"] = Parse("""{"type": "string", "format": "binary"}"""));

        HasProblem(problems, "/components/schemas/AttachPictureForm", "exactly one binary property");
    }

    [Fact]
    public void A_form_part_that_is_a_number_stops_the_run()
    {
        var problems = ReadChanged(d => Schema(d, "AttachPictureForm")["properties"]!["caption"] = Parse("""{"type": "integer"}"""));

        HasProblem(problems, "/components/schemas/AttachPictureForm/properties/caption", "A form property is binary, a string");
    }

    [Fact]
    public void A_binary_property_outside_a_form_stops_the_run()
    {
        var problems = ReadChanged(d => Schema(d, "WidgetBody")["properties"]!["note"] = Parse("""{"type": "string", "format": "binary"}"""));

        HasProblem(problems, "/components/schemas/WidgetBody/properties/note", "accepted only in a form body schema");
    }

    [Fact]
    public void A_form_schema_used_as_JSON_stops_the_run()
    {
        var problems = ReadChanged(d =>
            Operation(d, Widgets, "post")["requestBody"]!["content"]!["application/json"]!["schema"] =
                Parse("""{"$ref": "#/components/schemas/AttachPictureForm"}"""));

        HasProblem(problems, "/components/schemas/AttachPictureForm", "The form schema AttachPictureForm is also used as JSON");
    }

    [Fact]
    public void A_form_schema_as_a_property_stops_the_run()
    {
        var problems = ReadChanged(d => Schema(d, "WidgetBody")["properties"]!["note"] = Parse("""{"$ref": "#/components/schemas/AttachPictureForm"}"""));

        HasProblem(problems, "/components/schemas/WidgetBody/properties/note", "A form schema is used only as a form body");
    }

    [Fact]
    public void A_binary_answer_with_another_schema_stops_the_run()
    {
        var problems = ReadChanged(d =>
            Operation(d, Picture, "get")["responses"]!["200"]!["content"]!["application/octet-stream"]!["schema"]!["maxLength"] = 10);

        HasProblem(problems, GetPicturePointer + "/responses/200/content/application~1octet-stream", "A binary answer is a 200 whose schema is exactly");
    }

    [Fact]
    public void A_binary_answer_that_is_not_a_200_stops_the_run()
    {
        var problems = ReadChanged(d =>
        {
            var responses = Operation(d, Picture, "get")["responses"]!.AsObject();
            responses["201"] = responses["200"]!.DeepClone();
            responses.Remove("200");
        });

        HasProblem(problems, GetPicturePointer + "/responses/201/content/application~1octet-stream", "A binary answer is a 200");
    }

    [Fact]
    public void A_binary_answer_beside_JSON_stops_the_run()
    {
        var problems = ReadChanged(d =>
            Operation(d, Picture, "get")["responses"]!["200"]!["content"]!["application/json"] =
                Parse("""{"schema": {"$ref": "#/components/schemas/WidgetBody"}}"""));

        Assert.Contains(problems, p => p.Pointer.StartsWith(GetPicturePointer + "/responses/200/content", StringComparison.Ordinal));
    }

    [Fact]
    public void A_binary_answer_to_a_change_stops_the_run()
    {
        var problems = ReadChanged(d =>
        {
            var path = d["paths"]![Picture]!.AsObject();
            var download = path["get"]!.DeepClone();
            path.Remove("get");
            path["delete"] = download;
        });

        HasProblem(problems, "/paths/~1v1~1widgets~1{widget_id}~1picture/delete/responses/200", "A binary answer belongs to a GET");
    }

    [Fact]
    public void Reader_skips_a_websocket_operation_and_refuses_a_mark_that_is_not_true()
    {
        Assert.DoesNotContain(ReadReal().Operations, o => o.Id == "realtime.connect");
        Assert.DoesNotContain(ReadChanged(d => Operation(d, Widgets, "get")["x-orvano-websocket"] = true),
            p => p.Pointer.Contains(ListPointer, StringComparison.Ordinal));
        HasProblem(ReadChanged(d => Operation(d, Widgets, "get")["x-orvano-websocket"] = "yes"), ListPointer + "/x-orvano-websocket",
            "x-orvano-websocket must be true when present.");
    }

    [Fact]
    public void Reader_skips_a_url_operation_and_refuses_a_mark_that_is_not_true()
    {
        Assert.DoesNotContain(ReadReal().Operations, o => o.Id == "file.serve");
        Assert.Contains(ReadReal().Operations, o => o.Id == "file.sign_url");
        Assert.DoesNotContain(ReadChanged(d => Operation(d, Widgets, "get")["x-orvano-url"] = true),
            p => p.Pointer.Contains(ListPointer, StringComparison.Ordinal));
        HasProblem(ReadChanged(d => Operation(d, Widgets, "get")["x-orvano-url"] = "yes"), ListPointer + "/x-orvano-url",
            "x-orvano-url must be true when present.");
    }

    [Fact]
    public void Reader_skips_a_tus_operation_accepts_head_only_on_one_and_refuses_a_mark_that_is_not_true()
    {
        var real = ReadReal().Operations;
        Assert.DoesNotContain(real, o => o.Id is "upload.create" or "upload.head" or "upload.append" or "upload.cancel" or "bucket_upload.append");
        Assert.Contains(real, o => o.Id == "upload.get");
        Assert.Contains(real, o => o.Id == "bucket_upload.get");

        Assert.DoesNotContain(ReadChanged(d => Operation(d, Widgets, "get")["x-orvano-tus"] = true),
            p => p.Pointer.Contains(ListPointer, StringComparison.Ordinal));
        HasProblem(ReadChanged(d => Operation(d, Widgets, "get")["x-orvano-tus"] = "yes"), ListPointer + "/x-orvano-tus",
            "x-orvano-tus must be true when present.");

        // HEAD is read only on a tus operation.
        static void AddHead(System.Text.Json.Nodes.JsonObject document, bool tus)
        {
            var head = Operation(document, Widgets, "get").DeepClone().AsObject();
            head["operationId"] = "widget.head";
            if (tus)
            {
                head["x-orvano-tus"] = true;
            }

            document["paths"]![Widgets]!["head"] = head;
        }

        Assert.DoesNotContain(ReadChanged(d => AddHead(d, tus: true)), p => p.Pointer.Contains("/head", StringComparison.Ordinal));
        HasProblem(ReadChanged(d => AddHead(d, tus: false)), "/paths/~1v1~1widgets/head", "head is not accepted in a path item.");
    }
}
