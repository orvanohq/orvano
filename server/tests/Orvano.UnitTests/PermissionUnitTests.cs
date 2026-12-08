using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Auth.Users;
using Orvano.Modules.Database.Changes;
using Orvano.Modules.Database.Schema;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>The pure parts of spec 0030: principals, the claims, the compiler, the evaluator and <c>set_rules</c> in the planner (AC-1 to AC-5, AC-12, AC-13, AC-15).</summary>
public sealed class PermissionUnitTests
{
    private static readonly PlanTarget Target = new("prj_01h455vb4pex5vsknk084sn02q", "prj_01h455vb4pex5vsknk084sn02q_api");

    // ---- Principals -----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("any")]
    [InlineData("guests")]
    [InlineData("users")]
    [InlineData("owner")]
    [InlineData("label:pro")]
    [InlineData("label:0")]
    [InlineData("label:a-b_c")]
    public void A_good_principal_parses_and_prints_as_sent(string text)
    {
        Assert.True(Principal.TryParse(text, out var principal, out var error), error);
        Assert.Equal(text, principal.ToString());
    }

    [Fact]
    public void A_user_principal_takes_only_the_canonical_id()
    {
        var user = UserId.New();
        Assert.True(Principal.TryParse("user:" + user, out var principal, out _));
        Assert.Equal(PrincipalKind.User, principal.Kind);
        Assert.Equal(user.Value, principal.User!.Value.Value);
        Assert.False(Principal.TryParse("user:" + user.ToString().ToUpperInvariant(), out _, out _));
        Assert.False(Principal.TryParse("user:" + ProjectId.New(), out _, out _));
    }

    // covers: AC-15 (quotes, semicolons and uppercase never reach SQL)
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Any")]
    [InlineData("owner ")]
    [InlineData("everyone")]
    [InlineData("label:")]
    [InlineData("label:Pro")]
    [InlineData("label:a'b")]
    [InlineData("label:a;b")]
    [InlineData("label:pro\n")]
    [InlineData("label:-pro")]
    [InlineData("label:abcdefghijklmnopqrstuvwxyz0123456789x")]
    [InlineData("user:usr_nope")]
    [InlineData("user:")]
    [InlineData("label:pr\u043E")]
    [InlineData("label:\uFF50\uFF52\uFF4F")]
    [InlineData("label:pro\u0000")]
    [InlineData("any\u200B")]
    [InlineData("label:pro\u0027--")]
    public void A_bad_principal_is_refused_with_a_reason(string? text)
    {
        Assert.False(Principal.TryParse(text, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData("pro")]
    [InlineData("a")]
    [InlineData("Pro")]
    [InlineData("pro\n")]
    [InlineData("-x")]
    [InlineData("x-")]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123456789")]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123456789x")]
    [InlineData("a b")]
    public void The_label_format_equals_spec_0027s(string label) => Assert.Equal(UserLabels.IsValid(label), Principal.IsLabel(label));

    [Fact]
    public void Lists_are_stored_in_one_order_without_repeats()
    {
        var a = UserId.New();
        var b = UserId.New();
        var rules = PermissionRules.Parse(["label:pro", $"user:{b}", "owner", "any", $"user:{a}", "label:admin", "users", "guests", "any"], [], [], []);
        var expectedUsers = new[] { $"user:{a}", $"user:{b}" }.Order(StringComparer.Ordinal);
        Assert.Equal(["any", "guests", "users", "owner", .. expectedUsers, "label:admin", "label:pro"], rules.Read.Select(p => p.ToString()));
    }

    // ---- Claims ---------------------------------------------------------------------------------------------------

    [Fact]
    public void Claims_hold_the_type_and_for_a_user_the_uuid_and_labels()
    {
        var user = Guid.CreateVersion7();
        Assert.Equal($$"""{"type":"user","uid":"{{user:D}}","labels":["admin","pro"]}""", CallerClaims.Of(new PermissionCaller(CallerKind.User, user, ["admin", "pro"], false)));
        Assert.Equal($$"""{"type":"user","uid":"{{user:D}}","labels":[]}""", CallerClaims.Of(new PermissionCaller(CallerKind.User, user, [], false)));
        Assert.Equal("""{"type":"guest"}""", CallerClaims.Of(new PermissionCaller(CallerKind.Guest, null, [], false)));
        Assert.Equal("""{"type":"agent"}""", CallerClaims.Of(new PermissionCaller(CallerKind.Agent, null, [], true)));
        Assert.Equal("""{"type":"api_key"}""", CallerClaims.Of(new PermissionCaller(CallerKind.ApiKey, null, [], true)));
        Assert.Equal("""{"type":"account"}""", CallerClaims.Of(new PermissionCaller(CallerKind.Account, null, [], true)));
    }

    // ---- Compiler -------------------------------------------------------------------------------------------------

    [Fact]
    public void Each_principal_compiles_to_its_fixed_expression()
    {
        var user = UserId.New();
        Assert.Equal("(true)", Compile("any"));
        Assert.Equal("((SELECT orvano_rls.uid()) IS NULL)", Compile("guests"));
        Assert.Equal("((SELECT orvano_rls.uid()) IS NOT NULL)", Compile("users"));
        Assert.Equal("(\"owner_id\" = (SELECT orvano_rls.uid()))", Compile("owner"));
        Assert.Equal($"((SELECT orvano_rls.uid()) = '{user.Value:D}'::uuid)", Compile("user:" + user));
        Assert.Equal("((SELECT orvano_rls.labels()) @> ARRAY['pro']::text[])", Compile("label:pro"));
        Assert.Equal("(true) OR (\"owner_id\" = (SELECT orvano_rls.uid()))", RuleCompiler.Expression(PermissionRules.Parse(["owner", "any"], [], [], []).Read));
        Assert.Null(RuleCompiler.Expression([]));
    }

    // covers: AC-4
    [Fact]
    public void Statements_drop_all_four_then_create_one_per_allowed_action_then_the_guard()
    {
        var rules = PermissionRules.Parse(["owner"], ["users"], ["owner"], []);
        var statements = RuleCompiler.Statements("\"s\".\"t\"", "\"s_api\"", rules);

        Assert.Equal(
        [
            "DROP POLICY IF EXISTS \"orvano_read\" ON \"s\".\"t\"",
            "DROP POLICY IF EXISTS \"orvano_create\" ON \"s\".\"t\"",
            "DROP POLICY IF EXISTS \"orvano_update\" ON \"s\".\"t\"",
            "DROP POLICY IF EXISTS \"orvano_delete\" ON \"s\".\"t\"",
            "CREATE POLICY \"orvano_read\" ON \"s\".\"t\" AS PERMISSIVE FOR SELECT TO \"s_api\" USING ((\"owner_id\" = (SELECT orvano_rls.uid())))",
            "CREATE POLICY \"orvano_create\" ON \"s\".\"t\" AS PERMISSIVE FOR INSERT TO \"s_api\" WITH CHECK ((((SELECT orvano_rls.uid()) IS NOT NULL)) AND (\"owner_id\" IS NULL OR \"owner_id\" = (SELECT orvano_rls.uid())))",
            "CREATE POLICY \"orvano_update\" ON \"s\".\"t\" AS PERMISSIVE FOR UPDATE TO \"s_api\" USING (((\"owner_id\" = (SELECT orvano_rls.uid()))) AND ((\"owner_id\" = (SELECT orvano_rls.uid())))) WITH CHECK ((\"owner_id\" = (SELECT orvano_rls.uid())))",
            "CREATE OR REPLACE TRIGGER \"orvano_owner_guard\" BEFORE UPDATE OF \"owner_id\" ON \"s\".\"t\" FOR EACH ROW EXECUTE FUNCTION orvano_rls.guard_owner()",
        ], statements);
        Assert.DoesNotContain(statements, s => s.Contains("FORCE", StringComparison.Ordinal));
    }

    // ---- Evaluator ------------------------------------------------------------------------------------------------

    [Fact]
    public void The_evaluator_answers_owner_rules_and_ownership_like_the_policies()
    {
        var a = Guid.CreateVersion7();
        var b = Guid.CreateVersion7();
        var userA = new PermissionCaller(CallerKind.User, a, [], false);
        var guest = new PermissionCaller(CallerKind.Guest, null, [], false);
        var key = new PermissionCaller(CallerKind.ApiKey, null, [], true);
        var rules = PermissionRules.Parse(["owner"], ["users"], ["owner"], ["owner"]);

        Assert.True(rules.CanRead(userA, a));
        Assert.False(rules.CanRead(userA, b));
        Assert.False(rules.CanRead(userA, null));
        Assert.True(rules.CanCreate(userA, a));
        Assert.True(rules.CanCreate(userA, null));
        Assert.False(rules.CanCreate(userA, b));
        Assert.False(rules.CanCreate(guest, null));
        Assert.True(rules.CanUpdate(userA, a, a));
        Assert.False(rules.CanUpdate(userA, a, b));
        Assert.False(rules.CanUpdate(userA, b, b));
        Assert.True(rules.CanDelete(userA, a));
        Assert.False(rules.CanDelete(userA, b));
        Assert.True(rules.CanUpdate(key, a, b));
        Assert.True(rules.CanRead(key, null));
    }

    [Fact]
    public void Update_and_delete_need_read_and_labels_and_guests_match_as_documented()
    {
        var a = Guid.CreateVersion7();
        var pro = new PermissionCaller(CallerKind.User, a, ["pro"], false);
        var plain = new PermissionCaller(CallerKind.User, a, [], false);
        var agent = new PermissionCaller(CallerKind.Agent, null, [], false);
        var guest = new PermissionCaller(CallerKind.Guest, null, [], false);

        var noRead = PermissionRules.Parse([], [], ["any"], ["any"]);
        Assert.False(noRead.CanUpdate(pro, null, null));
        Assert.False(noRead.CanDelete(pro, null));

        var labels = PermissionRules.Parse(["label:pro"], [], [], []);
        Assert.True(labels.CanRead(pro, null));
        Assert.False(labels.CanRead(plain, null));

        var guests = PermissionRules.Parse(["guests"], [], [], []);
        Assert.True(guests.CanRead(agent, null));
        Assert.True(guests.CanRead(guest, null));
        Assert.False(guests.CanRead(plain, null));
        Assert.False(PermissionRules.Empty.CanRead(guest, null));
    }

    // ---- set_rules in the validator and the planner ---------------------------------------------------------------

    // covers: AC-2
    [Fact]
    public void Shape_errors_name_each_principal_and_collect_every_failure()
    {
        var operations = new[]
        {
            new MigrationOperation { Type = "set_rules", Table = "posts", Rules = new TableRulesChange { Read = ["any", "everyone", "any"], Update = [.. Enumerable.Repeat("owner", 51)] } },
            new MigrationOperation { Type = "set_rules", Table = "posts" },
            new MigrationOperation { Type = "set_rules", Table = "posts", Rules = new TableRulesChange() },
            new MigrationOperation { Type = "create_table", Table = "posts", Rules = new TableRulesChange { Read = ["any"] } },
        };

        var errors = OperationValidator.Validate(null, operations);

        Assert.Equal(
        [
            ("operations[0].rules.read[1]", "invalid_value"),
            ("operations[0].rules.read[2]", "duplicate"),
            ("operations[0].rules.update", "too_long"),
            ("operations[1].rules", "required"),
            ("operations[2].rules", "required"),
            ("operations[3].rules", "invalid"),
        ], errors.Select(e => (e.Field, e.Code)));
    }

    // covers: AC-1, AC-3
    [Fact]
    public void Set_rules_merges_over_the_current_rules_and_fills_the_operation()
    {
        var document = Planned(SchemaDocument.Empty, Create("posts"), Rules("posts", read: ["owner"], create: ["users"])).Document;
        var plan = Planned(document, Rules("posts", read: ["any", "owner"]));

        var rules = Assert.Single(plan.Operations).Rules!;
        Assert.Equal(["any", "owner"], rules.Read);
        Assert.Equal(["users"], rules.Create);
        Assert.Empty(rules.Update!);
        Assert.Equal(new TableRules(["any", "owner"], ["users"], [], []).Read, plan.Document.Find("posts")!.Rules.Read);
        Assert.Contains(plan.Statements, s => s.StartsWith("CREATE POLICY \"orvano_create\"", StringComparison.Ordinal));
    }

    // covers: AC-3
    [Fact]
    public void Set_rules_refuses_a_missing_table_no_change_and_update_without_read()
    {
        var document = Planned(SchemaDocument.Empty, Create("posts"), Rules("posts", read: ["owner"])).Document;

        Assert.Equal([("operations[0].table", "table_not_found")], Refused(document, Rules("nope", read: ["any"])));
        Assert.Equal([("operations[0]", "no_change")], Refused(document, Rules("posts", read: ["owner"])));
        Assert.Equal([("operations[0]", "no_change")], Refused(Planned(SchemaDocument.Empty, Create("t")).Document, Rules("t", read: [])));
        Assert.Equal([("operations[0].rules.update", "needs_read"), ("operations[0].rules.delete", "needs_read")],
            Refused(document, Rules("posts", read: [], update: ["owner"], delete: ["owner"])));
    }

    [Fact]
    public void Rename_keeps_rules_drop_removes_them_and_a_document_without_rules_reads_empty()
    {
        var document = Planned(SchemaDocument.Empty, Create("posts"), Rules("posts", read: ["any"])).Document;
        var renamed = Planned(document, new MigrationOperation { Type = "rename_table", Table = "posts", NewName = "notes" }).Document;
        Assert.Equal(["any"], renamed.Find("notes")!.Rules.Read);

        var json = document.ToJson().Replace(",\"rules\":{\"read\":[\"any\"],\"create\":[],\"update\":[],\"delete\":[]}", "", StringComparison.Ordinal);
        Assert.DoesNotContain("rules", json, StringComparison.Ordinal);
        Assert.Same(TableRules.Empty, SchemaDocument.FromJson(json).Find("posts")!.Rules);
    }

    // covers: AC-13
    [Fact]
    public void Warnings_say_when_a_table_opens_and_when_callers_lose_access()
    {
        var created = Planned(SchemaDocument.Empty, Create("posts"), Rules("posts", read: ["any"]));
        Assert.Equal([("exposes", "posts")], created.Warnings.Select(w => (w.Kind, w.Target)));

        var document = Planned(SchemaDocument.Empty, Create("posts"), Rules("posts", read: ["users"], update: ["users"])).Document;
        var narrowed = Planned(document, Rules("posts", read: ["owner"], create: ["guests"]));
        Assert.Equal(
        [
            ("locks", "posts"),
            ("exposes", "posts"),
            ("breaking", "posts"),
            ("breaking", "posts"),
        ], narrowed.Warnings.Select(w => (w.Kind, w.Target)));
        Assert.Contains("users lose read", narrowed.Warnings[2].Message, StringComparison.Ordinal);
        Assert.Contains("lose read on posts, and with it update", narrowed.Warnings[3].Message, StringComparison.Ordinal);

        var opened = Planned(document, Rules("posts", read: ["any"]));
        Assert.Equal([("locks", "posts"), ("exposes", "posts")], opened.Warnings.Select(w => (w.Kind, w.Target)));
    }

    private static string Compile(string principal) => RuleCompiler.Expression(PermissionRules.Parse([principal], [], [], []).Read)!;

    private static PlanResult Planned(SchemaDocument document, params MigrationOperation[] operations)
    {
        Assert.Empty(OperationValidator.Validate(null, operations));
        var (plan, errors) = MigrationPlanner.Plan(document, operations, Target);
        Assert.Empty(errors);
        return plan!;
    }

    private static List<(string Field, string Code)> Refused(SchemaDocument document, params MigrationOperation[] operations)
    {
        Assert.Empty(OperationValidator.Validate(null, operations));
        var (plan, errors) = MigrationPlanner.Plan(document, operations, Target);
        Assert.Null(plan);
        return [.. errors.Select(e => (e.Field, e.Code))];
    }

    private static MigrationOperation Create(string table) => new() { Type = "create_table", Table = table };

    private static MigrationOperation Rules(string table, string[]? read = null, string[]? create = null, string[]? update = null, string[]? delete = null) => new()
    {
        Type = "set_rules",
        Table = table,
        Rules = new TableRulesChange { Read = read, Create = create, Update = update, Delete = delete },
    };
}
