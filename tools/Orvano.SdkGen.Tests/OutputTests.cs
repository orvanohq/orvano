using System.Text.RegularExpressions;
using Orvano.SdkGen.Contract;
using Orvano.SdkGen.Targets;
using static Orvano.SdkGen.Tests.TestContract;

namespace Orvano.SdkGen.Tests;

/// <summary>What the generated files hold: error codes, doc comments, escaping and the type rules (spec 0015, AC-10, AC-11, AC-12).</summary>
public sealed partial class OutputTests
{
    private static readonly Lazy<Dictionary<string, string>> Fixture = new(() => Produce(ReadFixture(), fixture: true));
    private static readonly Lazy<Dictionary<string, string>> Real = new(() => Produce(ReadReal(), fixture: false));

    private static Dictionary<string, string> Produce(ContractSet contract, bool fixture)
    {
        var (sets, problems) = GenerateCommand.Produce(contract, "contract", fixture, [], Map(fixture), referenceText: PageMap(fixture));
        Assert.Empty(problems);
        return sets.SelectMany(s => s.Files).ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
    }

    private static string FixtureFile(string target, string file) =>
        Fixture.Value[TargetTable.Find(target)!.FixtureFolder + file];

    [Fact]
    public void The_committed_output_is_current()
    {
        var stderr = new StringWriter();

        var real = GenerateCommand.Run(["generate", "--check", "--root", Root], TextWriter.Null, stderr);
        var fixture = GenerateCommand.Run(["generate", "--check", "--fixture", "--root", Root], TextWriter.Null, stderr);

        Assert.True(real == 0 && fixture == 0, stderr.ToString());
    }

    [Fact]
    public void Each_error_file_holds_its_declared_codes_and_every_platform_code()
    {
        var contract = ReadFixture();
        var declared = contract.Operations.SelectMany(o => o.Errors).ToHashSet(StringComparer.Ordinal);
        var platform = contract.Errors.Select(e => e.Code).Where(c => !declared.Contains(c)).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("internal.error", platform);

        HashSet<string> Expected(params Surface[] surfaces) =>
        [
            .. contract.Operations.Where(o => surfaces.Contains(o.Surface)).SelectMany(o => o.Errors),
            .. platform,
        ];

        Assert.Equal(Expected(Surface.Client), TsCodes(FixtureFile("ts-client", "errors.ts")));
        Assert.Equal(Expected(Surface.Client, Surface.Server), TsCodes(FixtureFile("ts-server", "errors.ts")));
        Assert.Equal(Expected(Surface.Management), TsCodes(FixtureFile("ts-management", "errors.ts")));
        Assert.Equal(Expected(Surface.Client), DartCodes(FixtureFile("dart-client", "errors.dart")));
        Assert.Equal(Expected(Surface.Client, Surface.Server), DartCodes(FixtureFile("dart-server", "errors.dart")));
        Assert.Equal(Expected(Surface.Client, Surface.Server), CsCodes(FixtureFile("cs-server", "Errors.g.cs")));
    }

    [Fact]
    public void A_code_used_by_one_surface_stays_out_of_the_other()
    {
        Assert.DoesNotContain("\"gadget.locked\"", FixtureFile("ts-client", "errors.ts"), StringComparison.Ordinal);
        Assert.Contains("\"gadget.locked\"", FixtureFile("ts-server", "errors.ts"), StringComparison.Ordinal);
        Assert.DoesNotContain("\"gizmo.not_found\"", FixtureFile("ts-server", "errors.ts"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_target_with_no_declared_codes_still_writes_the_platform_codes()
    {
        var contract = ReadFixture();
        var bare = contract with
        {
            Operations = [.. contract.Operations.Select(o => o.Surface == Surface.Management ? o with { Errors = [] } : o)],
        };
        var declared = bare.Operations.SelectMany(o => o.Errors).ToHashSet(StringComparer.Ordinal);
        var platform = bare.Errors.Select(e => e.Code).Where(c => !declared.Contains(c)).ToHashSet(StringComparer.Ordinal);
        var files = Produce(bare, fixture: true);
        var codes = TsCodes(files[TargetTable.Find("ts-management")!.FixtureFolder + "errors.ts"]);

        Assert.Contains("internal.error", codes);
        Assert.Equal(platform, codes);
    }

    [Fact]
    public void An_error_code_has_its_title_as_doc()
    {
        Assert.Contains("  /** Widget not found */\n  | \"widget.not_found\"", FixtureFile("ts-client", "errors.ts"), StringComparison.Ordinal);
        Assert.Contains("  /// Widget not found\n  static const String widgetNotFound = 'widget.not_found';", FixtureFile("dart-client", "errors.dart"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_method_doc_holds_the_role_the_secret_warning_and_the_codes()
    {
        var gizmo = FixtureFile("ts-management", "services/gizmo.ts");

        Assert.Contains("""
               * Make a gizmo.
               *
               * Needs the role developer.
               * Shows a secret once. Do not log or store the answer.
               * Errors: `auth.required`, `gizmo.limit_reached`.
            """.Replace("\r\n", "\n", StringComparison.Ordinal), gizmo, StringComparison.Ordinal);
    }

    [Fact]
    public void A_multi_line_description_keeps_its_lines()
    {
        Assert.Contains("  /// List widgets, newest first.\n  ///\n  /// Filters combine.\n  ///\n  /// A filter left out matches every widget.\n",
            FixtureFile("dart-client", "services/widget.dart"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_comment_end_in_a_summary_is_escaped()
    {
        var widget = FixtureFile("ts-client", "services/widget.ts");

        Assert.Contains("A comment ends with *\\/ and stays a comment.", widget, StringComparison.Ordinal);
        Assert.DoesNotContain("ends with */", widget, StringComparison.Ordinal);
    }

    [Fact]
    public void TypeScript_types_follow_the_type_rules()
    {
        var models = FixtureFile("ts-client", "models.ts");

        Assert.Contains("export type WidgetId = `wdg_${string}`;", models, StringComparison.Ordinal);
        Assert.Contains("export type Widget = {", models, StringComparison.Ordinal);
        Assert.DoesNotContain("WidgetBody", models, StringComparison.Ordinal);
        Assert.DoesNotContain("WidgetBodyPage", models, StringComparison.Ordinal);
        Assert.Contains("  created_at: string;", models, StringComparison.Ordinal);
        Assert.Contains("  expires_at: string | null;", models, StringComparison.Ordinal);
        Assert.Contains("  owner: Owner | null;", models, StringComparison.Ordinal);
        Assert.Contains("  part_ids: string[];", models, StringComparison.Ordinal);
        Assert.Contains("  metadata: unknown;", models, StringComparison.Ordinal);
        Assert.Contains("Promise<Page<Widget>>", FixtureFile("ts-client", "services/widget.ts"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_response_enum_is_open_and_a_request_only_enum_is_closed_in_TypeScript()
    {
        var models = FixtureFile("ts-client", "models.ts");
        var widget = FixtureFile("ts-client", "services/widget.ts");

        Assert.Contains("\"round\" | \"square\" | (string & {})", models, StringComparison.Ordinal);
        Assert.Contains("  tags?: (\n    | \"fresh\"\n    | \"sale\"\n    | \"gift\"\n    | \"rare\"\n  )[];", models, StringComparison.Ordinal);
        Assert.Contains("  color?: \"red\" | \"light_blue\";", widget, StringComparison.Ordinal);
    }

    [Fact]
    public void Dart_models_follow_the_type_rules()
    {
        var models = FixtureFile("dart-client", "models.dart");

        Assert.Contains("final class Widget {", models, StringComparison.Ordinal);
        Assert.Contains("  final DateTime createdAt;", models, StringComparison.Ordinal);
        Assert.Contains("  final DateTime? expiresAt;", models, StringComparison.Ordinal);
        Assert.Contains("  final List<String> partIds;", models, StringComparison.Ordinal);
        Assert.Contains("  final String id;", models, StringComparison.Ordinal);
        Assert.Contains("factory Widget.fromJson(Map<String, Object?> json)", models, StringComparison.Ordinal);
        Assert.Contains("Map<String, Object?> toJson()", models, StringComparison.Ordinal);
        Assert.DoesNotContain("toString", models, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Dart_field_named_other_compares_its_own_value()
    {
        var models = FixtureFile("dart-client", "models.dart");

        Assert.Contains("this.other == other.other", models, StringComparison.Ordinal);
        Assert.Contains("  final String? other;", models, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_Dart_enum_has_unknown_that_cannot_be_sent()
    {
        var models = FixtureFile("dart-client", "models.dart");
        var enums = DartEnum().Matches(models).Select(m => m.Groups[1].Value).ToList();

        Assert.NotEmpty(enums);
        Assert.Contains("WidgetListColor", enums);
        Assert.Equal(enums.Count, UnknownMember().Count(models));
        Assert.Contains("throw StateError(", models, StringComparison.Ordinal);
    }

    [Fact]
    public void A_server_target_extends_its_client_classes()
    {
        Assert.Contains("class WidgetServerService extends WidgetService", FixtureFile("ts-server", "services/widget.ts"), StringComparison.Ordinal);
        Assert.Contains("override get dryRun(): WidgetServerDryRun", FixtureFile("ts-server", "services/widget.ts"), StringComparison.Ordinal);
        Assert.Contains("class WidgetServerService extends WidgetService", FixtureFile("dart-server", "services/widget.dart"), StringComparison.Ordinal);
    }

    [Fact]
    public void Generated_code_imports_only_the_seam_and_its_own_files()
    {
        // The API reference (spec 0099) is documentation, not code: it shows an address and the Authorization header.
        foreach (var (path, text) in Fixture.Value.Concat(Real.Value).Where(f => !f.Key.Contains("api/reference/", StringComparison.Ordinal) && !f.Key.Contains("/api-docs/", StringComparison.Ordinal)))
        {
            foreach (Match import in Import().Matches(text))
            {
                var target = import.Groups[1].Value;
                Assert.True(
                    target.StartsWith('.') || target is "orvano" or "package:orvano/src/core/core.dart",
                    $"{path} imports {target}.");
            }

            Assert.DoesNotContain("fetch(", text, StringComparison.Ordinal);
            Assert.DoesNotContain("://", text, StringComparison.Ordinal);
            // The header name on its own word; spec 0063's AgentAuthorization types carry it inside a longer name.
            Assert.DoesNotMatch(@"\bAuthorization\b", text);
        }
    }

    [Fact]
    public void Every_method_makes_one_request()
    {
        var ts = Real.Value.Where(f => f.Key.EndsWith(".ts", StringComparison.Ordinal) && f.Key.Contains("/services/", StringComparison.Ordinal));
        var requests = ts.Sum(f => Regex.Count(f.Value, @"\.request<"));
        var operations = ReadReal().Operations;
        var dryRuns = operations.Count(o => o.DryRun);

        Assert.Equal(operations.Count + dryRuns, requests);
    }

    private static HashSet<string> TsCodes(string text) =>
        [.. TsCode().Matches(text).Select(m => m.Groups[1].Value)];

    private static HashSet<string> CsCodes(string text) =>
        [.. CsCode().Matches(text).Select(m => m.Groups[1].Value)];

    [GeneratedRegex(@"^    public const string \w+ = ""([^""]+)"";$", RegexOptions.Multiline)]
    private static partial Regex CsCode();

    private static HashSet<string> DartCodes(string text) =>
        [.. DartCode().Matches(text).Select(m => m.Groups[1].Value)];

    [GeneratedRegex(@"^  \| ""([^""]+)""$", RegexOptions.Multiline)]
    private static partial Regex TsCode();

    [GeneratedRegex(@"static const String \w+ = '([^']+)';")]
    private static partial Regex DartCode();

    [GeneratedRegex(@"^enum (\w+) \{", RegexOptions.Multiline)]
    private static partial Regex DartEnum();

    [GeneratedRegex(@"^  unknown\(''\)", RegexOptions.Multiline)]
    private static partial Regex UnknownMember();

    [GeneratedRegex(@"^(?:import|export)\b[^;=]*?(?:from |import |export )[""']([^""']+)[""'];", RegexOptions.Multiline)]
    private static partial Regex Import();
}
