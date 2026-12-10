using System.Text.Json;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Modules.Database;
using Orvano.Modules.Database.Transactions;
using Orvano.Wire.Errors;

namespace Orvano.UnitTests;

/// <summary>
/// The body walk of spec 0038 with no database: unknown keys before shape (AC-5), made IDs sorted across steps and
/// <c>row_ref</c> resolved (AC-6), and the step naming of a problem (AC-4).
/// </summary>
public sealed class TransactionBodyUnitTests
{
    private static IReadOnlyList<TransactionStep> Read(string json)
    {
        using var document = JsonDocument.Parse(json, TransactionBody.Options);
        return TransactionBody.Read(document.RootElement.Clone());
    }

    private static ApiException Refused(string json) => Assert.Throws<ApiException>(() => Read(json));

    private static List<string> Fields(ApiException e) => [.. e.Errors!.Select(x => $"{x.Field} {x.Code}")];

    [Fact]
    public void Made_ids_ascend_across_steps_and_a_row_ref_takes_its_steps_id() // covers: AC-6
    {
        var steps = Read("""
            {"steps":[
              {"op":"create","table":"a","ref":"one","data":{}},
              {"op":"create_many","table":"b","rows":[{},{},{}]},
              {"op":"update","table":"a","row_ref":"one","data":{"x":1}},
              {"op":"create","table":"c","data":{}},
              {"op":"delete","table":"a","row_id":"0190A2B3-C4D5-7E6F-8A9B-0C1D2E3F4A5B"}
            ]}
            """);

        var made = steps.SelectMany(s => s.MadeIds).Select(g => g.ToString("D")).ToList();
        Assert.Equal(5, made.Count);
        Assert.Equal(made.Order(StringComparer.Ordinal), made);
        Assert.Equal(steps[0].MadeIds[0], steps[2].RowId);
        Assert.Equal(Guid.Parse("0190a2b3-c4d5-7e6f-8a9b-0c1d2e3f4a5b"), steps[4].RowId);
        Assert.Equal([DbTransactionOp.Create, DbTransactionOp.CreateMany, DbTransactionOp.Update, DbTransactionOp.Create, DbTransactionOp.Delete], steps.Select(s => s.Op));
    }

    [Fact]
    public void Unknown_keys_come_before_shape_and_name_the_op() // covers: AC-5
    {
        var e = Refused("""{"steps":[{"op":"delete","table":"a","data":{},"rows":1},{"table":5,"wat":true}]}""");

        Assert.Equal("request.unknown_field", e.Definition.Code);
        Assert.Equal(["steps[0].data unknown_field", "steps[0].rows unknown_field", "steps[1].wat unknown_field"], Fields(e));
        Assert.Equal("A delete step does not take data.", e.Errors![0].Detail);
        Assert.Equal("A delete step takes op, table, row_id, row_ref, filter.", e.Hint);
    }

    [Fact]
    public void An_optional_field_sent_as_null_counts_as_left_out() // covers: AC-2
    {
        var steps = Read("""{"steps":[{"op":"update","table":"a","ref":null,"row_id":"0190a2b3-c4d5-7e6f-8a9b-0c1d2e3f4a5b","row_ref":null,"data":{"x":1},"rows":null,"filter":null,"select":null}]}""");

        var step = Assert.Single(steps);
        Assert.Null(step.Filter);
        Assert.Null(step.Select);
        Assert.Null(step.Ref);
        Assert.Equal(["steps[0].data required"], Fields(Refused("""{"steps":[{"op":"create","table":"a","data":null}]}""")));
        Assert.Equal(["steps[0].op invalid_value"], Fields(Refused("""{"steps":[{"op":null,"table":"a"}]}""")));
    }

    [Theory]
    [InlineData("""{}""", "steps required")]
    [InlineData("""{"steps":{}}""", "steps invalid_type")]
    [InlineData("""{"steps":[]}""", "steps too_short")]
    [InlineData("""[1]""", "body invalid_type")]
    [InlineData("""{"steps":[1]}""", "steps[0] invalid_type")]
    [InlineData("""{"steps":[{"op":"upsert","table":"a"}]}""", "steps[0].op invalid_value")]
    [InlineData("""{"steps":[{"op":"create","table":"a","ref":"Ab","data":{}}]}""", "steps[0].ref invalid_value")]
    [InlineData("""{"steps":[{"op":"create","table":"a","ref":"a\n","data":{}}]}""", "steps[0].ref invalid_value")]
    [InlineData("{\"steps\":[{\"op\":\"create\",\"table\":\"a\",\"ref\":\"a234567890123456789012345678901234567890123456789012345678901234\",\"data\":{}}]}", "steps[0].ref invalid_value")]
    [InlineData("""{"steps":[{"op":"update","table":"a","row_id":"0190a2b3c4d57e6f8a9b0c1d2e3f4a5b","data":{"x":1}}]}""", "steps[0].row_id invalid_value")]
    [InlineData("""{"steps":[{"op":"update","table":"a","row_id":"0190a2b3-c4d5-7e6f-8a9b-0c1d2e3f4a5b","data":[]}]}""", "steps[0].data invalid_type")]
    [InlineData("""{"steps":[{"op":"create_many","table":"a","rows":{}}]}""", "steps[0].rows invalid_type")]
    [InlineData("""{"steps":[{"op":"create","table":"a","data":{},"select":5}]}""", "steps[0].select invalid_type")]
    public void Each_shape_failure_names_its_field(string json, string expected) // covers: AC-5
    {
        var e = Refused(json);

        Assert.Equal("request.validation_failed", e.Definition.Code);
        Assert.Equal([expected], Fields(e));
    }

    [Fact]
    public void A_row_ref_names_only_an_earlier_create_on_the_same_table() // covers: AC-5, AC-6
    {
        var e = Refused("""
            {"steps":[
              {"op":"delete","table":"a","row_ref":"later"},
              {"op":"create","table":"a","ref":"later","data":{}},
              {"op":"delete","table":"b","row_ref":"later"},
              {"op":"create","table":"a","ref":"later","data":{}}
            ]}
            """);

        Assert.Equal(["steps[0].row_ref invalid_value", "steps[2].row_ref invalid_value", "steps[3].ref invalid_value"], Fields(e));
        Assert.Equal("row_ref names a create step on another table.", e.Errors![1].Detail);
    }

    [Fact]
    public void Steps_and_rows_are_bounded() // covers: AC-9
    {
        var steps = string.Join(",", Enumerable.Repeat("""{"op":"delete","table":"a","row_id":"0190a2b3-c4d5-7e6f-8a9b-0c1d2e3f4a5b"}""", 101));
        Assert.Equal(["steps too_long"], Fields(Refused($$"""{"steps":[{{steps}}]}""")));

        var rows = string.Join(",", Enumerable.Repeat("{}", 600));
        Assert.Equal(["steps too_long"], Fields(Refused($$"""{"steps":[{"op":"create_many","table":"a","rows":[{{rows}}]},{"op":"create_many","table":"a","rows":[{{rows}}]}]}""")));
        var many = string.Join(",", Enumerable.Repeat("{}", 1_001));
        Assert.Equal(["steps[0].rows too_long"], Fields(Refused($$"""{"steps":[{"op":"create_many","table":"a","rows":[{{many}}]}]}""")));
    }

    [Fact]
    public void A_hostile_table_name_is_never_echoed() // covers: AC-4
    {
        var steps = Read("""{"steps":[{"op":"create","table":"a","data":{}},{"op":"delete","table":"x\"; DROP TABLE a; --","row_id":"0190a2b3-c4d5-7e6f-8a9b-0c1d2e3f4a5b"}]}""");

        var e = Assert.Throws<ApiException>(() => TransactionBody.CheckNames(steps));
        Assert.Equal("db.table_not_found", e.Definition.Code);
        Assert.Equal("Step 1 (delete a table): This project has no table by that name.", e.Detail);
        Assert.Equal(["steps[1].table not_found"], Fields(e));
    }

    [Fact]
    public void A_problem_is_named_under_its_step() // covers: AC-4
    {
        var steps = Read("""{"steps":[{"op":"create","table":"a","data":{}},{"op":"create_many","table":"b","rows":[{}]}]}""");

        var data = TransactionErrors.Name(new ApiException(PlatformErrors.ValidationFailed, "1 field failed validation.",
            errors: [new FieldError("body", "title", "invalid_type", "Text."), new FieldError("body", "body", "required", "Send one.")]), steps[0]);
        Assert.Equal("Step 0 (create a): 1 field failed validation.", data.Detail);
        Assert.Equal(["steps[0].data.title invalid_type", "steps[0] required"], Fields(data));
        Assert.All(data.Errors!, x => Assert.Equal("body", x.In));

        var rows = TransactionErrors.Name(new ApiException(DatabaseErrors.RelationNotFound, "A related row does not exist.",
            errors: [new FieldError("body", "rows[0].parent_id", "not_found", "No."), new FieldError("body", "parent_id", "not_found", "No.")]), steps[1]);
        Assert.Equal(["steps[1].rows[0].parent_id not_found", "steps[1].rows not_found"], Fields(rows));

        var query = TransactionErrors.Name(new ApiException(PlatformErrors.ValidationFailed, "Bad.", errors: [new FieldError("query", "filter[2]", "invalid_value", "Bad.")]), steps[0]);
        Assert.Equal(["steps[0].filter[2] invalid_value"], Fields(query));

        var none = TransactionErrors.Name(new ApiException(DatabaseErrors.UniqueViolation, "Taken."), steps[1]);
        Assert.Equal("Step 1 (create_many b): Taken.", none.Detail);
        Assert.Equal(new FieldError("body", "steps[1]", "step_failed", "Taken."), Assert.Single(none.Errors!));
    }
}
