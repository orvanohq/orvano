using Orvano.Contracts;
using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Database.Changes;
using Orvano.Modules.Database.Schema;
using Orvano.Modules.Realtime.Channels;
using Orvano.Modules.Storage;
using Orvano.Modules.Storage.References;

namespace Orvano.UnitTests;

/// <summary>Spec 0051: the file column's operations and plan, the link expiry, the caller facts and the settings.</summary>
public sealed class FileColumnUnitTests
{
    private const string Schema = "prj_01h455vb4pex5vsknk084sn02q";

    private static readonly PlanTarget Target = new(Schema, Schema + "_api", new HashSet<string>(StringComparer.Ordinal) { "photos", "docs" });

    private static MigrationOperation File(string table, string column, string? bucket, string? onRowDelete = null) => new()
    {
        Type = "add_column",
        Table = table,
        Column = column,
        ColumnType = "file",
        Bucket = bucket,
        OnRowDelete = onRowDelete,
    };

    private static MigrationOperation Alter(string table, string column, string? bucket = null, string? onRowDelete = null) => new()
    {
        Type = "alter_column",
        Table = table,
        Column = column,
        Bucket = bucket,
        OnRowDelete = onRowDelete,
    };

    private static MigrationOperation Create(string table) => new() { Type = "create_table", Table = table };

    private static List<(string Field, string Code)> Shape(params MigrationOperation[] operations) =>
        [.. OperationValidator.Validate(null, operations).Select(e => (e.Field, e.Code))];

    private static PlanResult Planned(SchemaDocument document, params MigrationOperation[] operations)
    {
        Assert.Empty(OperationValidator.Validate(null, operations));
        var (plan, errors) = MigrationPlanner.Plan(document, operations, Target);
        Assert.Empty(errors);
        return plan!;
    }

    private static IReadOnlyList<Orvano.Wire.Errors.FieldError> Errors(SchemaDocument document, params MigrationOperation[] operations)
    {
        var (_, errors) = MigrationPlanner.Plan(document, operations, Target);
        return errors;
    }

    private static SchemaDocument Posts() =>
        Planned(SchemaDocument.Empty, Create("posts"), File("posts", "photo", "photos"), new MigrationOperation { Type = "add_column", Table = "posts", Column = "title", ColumnType = "text" }).Document;

    [Fact]
    public void A_file_column_needs_a_well_formed_bucket_and_a_known_on_row_delete()
    {
        Assert.Equal([("operations[0].bucket", "required")], Shape(File("posts", "photo", null)));
        Assert.Equal([("operations[0].bucket", "invalid_format")], Shape(File("posts", "photo", "Bad Name")));
        Assert.Equal([("operations[0].on_row_delete", "invalid_value")], Shape(File("posts", "photo", "photos", "cascade")));
        Assert.Empty(Shape(File("posts", "photo", "photos", "delete")));

        var text = new MigrationOperation { Type = "add_column", Table = "posts", Column = "title", ColumnType = "text", Bucket = "photos", OnRowDelete = "keep" };
        Assert.Equal([("operations[0].bucket", "invalid"), ("operations[0].on_row_delete", "invalid")], Shape(text));
    }

    [Fact]
    public void The_planner_checks_the_bucket_and_stores_both_settings_with_no_sql()
    {
        var (refused, errors) = MigrationPlanner.Plan(SchemaDocument.Empty, [Create("posts"), File("posts", "photo", "nope")], Target);
        Assert.Null(refused);
        Assert.Equal(("operations[1].bucket", "bucket_not_found"), errors.Select(e => (e.Field, e.Code)).Single());

        var plan = Planned(SchemaDocument.Empty, Create("posts"), File("posts", "photo", "photos", "delete"));
        var column = plan.Document.Tables.Single().Columns.Single(c => c.Name == "photo");
        Assert.Equal("photos", column.Bucket);
        Assert.Equal(OnRowDelete.Delete, column.OnRowDelete);
        Assert.True(column.DeletesFileWithRow);
        Assert.Empty(plan.Confirm);
        Assert.Contains(plan.Statements, s => s.Contains("\"photo\" uuid", StringComparison.Ordinal));
        Assert.DoesNotContain(plan.Statements, s => s.Contains("REFERENCES", StringComparison.Ordinal) && s.Contains("photo", StringComparison.Ordinal));

        // A file column defaults to keep.
        Assert.Equal(OnRowDelete.Keep, Planned(SchemaDocument.Empty, Create("posts"), File("posts", "photo", "photos")).Document.Tables.Single().Columns.Single(c => c.Name == "photo").OnRowDelete);
    }

    [Fact]
    public void Altering_a_file_column_warns_and_turning_on_delete_needs_confirm()
    {
        var document = Posts();

        var moved = Planned(document, Alter("posts", "photo", bucket: "docs"));
        Assert.Empty(moved.Statements);
        Assert.Contains(moved.Warnings, w => w.Kind == "breaking");
        Assert.Empty(moved.Confirm);

        var armed = Planned(document, Alter("posts", "photo", onRowDelete: "delete"));
        Assert.Empty(armed.Statements);
        Assert.Contains(armed.Warnings, w => w.Kind == "destructive");
        Assert.Equal(["posts.photo"], armed.Confirm);

        // Moving a delete column to another bucket arms it for new files, so it needs confirm too.
        var movedArmed = Planned(armed.Document, Alter("posts", "photo", bucket: "docs"));
        Assert.Equal(["posts.photo"], movedArmed.Confirm);

        // Back to keep needs nothing, and the same values are no change.
        Assert.Empty(Planned(armed.Document, Alter("posts", "photo", onRowDelete: "keep")).Confirm);
        Assert.Contains(Errors(document, Alter("posts", "photo", bucket: "photos", onRowDelete: "keep")), e => e.Code == "no_change");

        // A missing bucket and a non file column are refused.
        Assert.Contains(Errors(document, Alter("posts", "photo", bucket: "nope")), e => e.Code == "bucket_not_found");
        Assert.Contains(Errors(document, Alter("posts", "title", onRowDelete: "delete")), e => e.Code == "invalid");
    }

    [Fact]
    public void A_column_made_before_spec_0051_reads_as_keep_with_no_bucket()
    {
        const string Old = """
            {"tables":[{"name":"posts","columns":[{"name":"photo","type":"file","required":false,"default":null,"values":null,"references":null,"on_delete":null,"system":false},
            {"name":"title","type":"text","required":false,"default":null,"values":null,"references":null,"on_delete":null,"system":false}],"indexes":[],"rules":null}]}
            """;
        var columns = SchemaDocument.FromJson(Old).Tables.Single().Columns;
        var photo = columns.Single(c => c.Name == "photo");
        Assert.Null(photo.Bucket);
        Assert.Equal(OnRowDelete.Keep, photo.OnRowDelete);
        Assert.False(photo.DeletesFileWithRow);
        Assert.Null(columns.Single(c => c.Name == "title").OnRowDelete);
    }

    [Fact]
    public void Two_reads_in_one_step_get_the_same_expiry_and_a_fraction_counts_as_a_whole_second()
    {
        var step = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000 - (1_800_000_000 % 300));
        var lifetime = TimeSpan.FromHours(1);
        var five = TimeSpan.FromMinutes(5);
        Assert.Equal(RowLinkExpiry.Of(step.AddSeconds(1), lifetime, five), RowLinkExpiry.Of(step.AddSeconds(299), lifetime, five));
        Assert.Equal(step.ToUnixTimeSeconds() + 3600, RowLinkExpiry.Of(step, lifetime, five));
        Assert.Equal(step.ToUnixTimeSeconds() + 3900, RowLinkExpiry.Of(step.AddMilliseconds(1), lifetime, five));
        Assert.Throws<ArgumentOutOfRangeException>(() => RowLinkExpiry.Of(step, lifetime, TimeSpan.Zero));
    }

    [Fact]
    public void The_caller_facts_cross_the_contract_and_come_back_the_same()
    {
        var user = Guid.CreateVersion7();
        foreach (var caller in new[]
        {
            new PermissionCaller(CallerKind.User, user, ["vip", "staff"], Bypass: false),
            PermissionCaller.Guest,
            new PermissionCaller(CallerKind.Agent, null, [], Bypass: false),
            new PermissionCaller(CallerKind.Agent, null, [], Bypass: true),
            new PermissionCaller(CallerKind.ApiKey, null, [], Bypass: true),
        })
        {
            var back = PermissionCaller.From(caller.ToRulesCaller());
            Assert.Equal(caller.Kind, back.Kind);
            Assert.Equal(caller.UserId, back.UserId);
            Assert.Equal(caller.Labels, back.Labels);
            Assert.Equal(caller.Bypass, back.Bypass);
        }

        Assert.Equal(RulesCallerKind.User, new PermissionCaller(CallerKind.User, user, [], Bypass: false).ToRulesCaller().Kind);
    }

    [Fact]
    public void The_job_payload_keeps_the_callers_facts_and_refuses_an_unknown_kind()
    {
        var user = Wire.Ids.UserId.New();
        var file = Wire.Ids.FileId.New();
        var deletion = new RowFilesDeletion(Wire.Ids.ProjectId.New(), "posts", Guid.CreateVersion7(),
            [new RowFile("photos", file), new RowFile("photos", file)], new RulesCaller(RulesCallerKind.User, user, ["vip"], Bypass: false), "shop");
        var payload = DeleteRowFiles.From(deletion);
        Assert.Single(payload.Files);
        Assert.Equal("shop", payload.Database);
        Assert.Equal("user", payload.CallerKind);
        Assert.Equal(deletion.Caller.Kind, payload.Caller().Kind);
        Assert.Equal(user, payload.Caller().UserId);
        Assert.Equal(["vip"], payload.Caller().Labels);
        Assert.Throws<Infrastructure.Jobs.PermanentJobException>(() => (payload with { CallerKind = "robot" }).Caller());
    }

    private static string? Failure(Action<RowLinkOptions> change, TimeSpan? maxLifetime = null)
    {
        var options = new StorageOptions { RootPath = "/var/lib/orvano/storage" };
        if (maxLifetime is { } max)
        {
            options.SignedUrls.MaxLifetime = max;
        }

        change(options.RowLinks);
        var result = new StorageOptionsValidator().Validate(null, options);
        return result.Failed ? result.FailureMessage : null;
    }

    [Fact]
    public void The_row_link_settings_are_checked_at_startup()
    {
        Assert.Null(Failure(_ => { }));
        Assert.Contains("Storage:RowLinks:Step", Failure(o => o.Step = TimeSpan.Zero), StringComparison.Ordinal);
        Assert.Contains("Storage:RowLinks:Step", Failure(o => o.Step = TimeSpan.FromHours(2)), StringComparison.Ordinal);
        Assert.Contains("Storage:RowLinks:Step", Failure(o => o.Step = TimeSpan.FromMilliseconds(1500)), StringComparison.Ordinal);
        Assert.Contains("Storage:RowLinks:Lifetime", Failure(o => o.Lifetime = TimeSpan.FromSeconds(30)), StringComparison.Ordinal);
        Assert.Contains("Storage:RowLinks:Lifetime", Failure(o => o.Lifetime = TimeSpan.FromDays(7)), StringComparison.Ordinal);
        Assert.Null(Failure(o => o.Lifetime = TimeSpan.FromDays(7) - TimeSpan.FromMinutes(5)));
        Assert.Contains("Storage:RowLinks:Lifetime", Failure(_ => { }, maxLifetime: TimeSpan.FromMinutes(30)), StringComparison.Ordinal);
    }

    [Fact]
    public void A_realtime_filter_on_a_file_column_takes_a_fil_id_and_matches_old_events_by_uuid()
    {
        var fields = new Dictionary<string, ColumnSummary>(StringComparer.Ordinal) { ["photo"] = new("photo", "file", false, []) };
        var file = Wire.Ids.FileId.New();
        using var filterJson = System.Text.Json.JsonDocument.Parse($$"""{"photo":"{{file}}"}""");
        var filter = RowFilter.TryRead(filterJson.RootElement.Clone(), fields, out _, out var problem);
        Assert.NotNull(filter);
        Assert.Null(problem);

        static System.Text.Json.JsonElement Row(string value) => System.Text.Json.JsonDocument.Parse($$"""{"photo":"{{value}}"}""").RootElement.Clone();
        Assert.True(filter.Matches(Row(file.ToString())));
        Assert.True(filter.Matches(Row(file.Value.ToString())));
        Assert.False(filter.Matches(Row(Wire.Ids.FileId.New().ToString())));
        Assert.False(filter.Matches(Row("nope")));

        using var plain = System.Text.Json.JsonDocument.Parse($$"""{"photo":"{{file.Value}}"}""");
        Assert.Null(RowFilter.TryRead(plain.RootElement.Clone(), fields, out var field, out var refused));
        Assert.Equal("photo", field);
        Assert.Contains("fil_", refused, StringComparison.Ordinal);
    }
}
