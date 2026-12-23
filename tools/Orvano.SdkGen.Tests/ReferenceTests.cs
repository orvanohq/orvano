using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Orvano.SdkGen.Contract;
using Orvano.SdkGen.Reference;
using static Orvano.SdkGen.Tests.TestContract;

namespace Orvano.SdkGen.Tests;

/// <summary>The API reference target and its page map (spec 0099, AC-5 to AC-10).</summary>
public sealed partial class ReferenceTests
{
    private const string Pages = "website/src/content/docs/docs/api/reference/";
    private const string FixturePages = "tools/fixtures/sdk-output/api-docs/";

    private static (IReadOnlyDictionary<string, string> Files, IReadOnlyList<ContractProblem> Problems) Produce(string? map, bool fixture = true, ContractSet? contract = null)
    {
        var (sets, problems) = GenerateCommand.Produce(contract ?? (fixture ? ReadFixture() : ReadReal()), "contract", fixture, ["api-docs"], referenceText: map);
        return (sets.SelectMany(s => s.Files).ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal), problems);
    }

    private static void Says(IReadOnlyList<ContractProblem> problems, string text) =>
        Assert.True(problems.Any(p => p.Message.Contains(text, StringComparison.Ordinal)),
            $"Expected a problem saying '{text}'. Got:{Environment.NewLine}{string.Join(Environment.NewLine, problems)}");

    [Fact]
    public void Every_operation_of_the_contract_is_on_exactly_one_page()
    {
        var (files, problems) = Produce(PageMap(fixture: false), fixture: false);
        Assert.Empty(problems);

        // Read from the document itself, so an operation no SDK wraps (the socket, tus, a served link) counts too.
        var expected = ReadReal().Document["paths"]!.AsObject()
            .SelectMany(p => p.Value!.AsObject())
            .Where(m => m.Value is JsonObject operation && operation.ContainsKey("operationId"))
            .Select(m => m.Value!["operationId"]!.GetValue<string>())
            .Order(StringComparer.Ordinal);
        var shown = files.Where(f => f.Key != Pages + "index.md" && f.Key != Pages + "events.md")
            .SelectMany(f => OperationHeading().Matches(f.Value).Select(m => m.Groups[1].Value))
            .Order(StringComparer.Ordinal);
        Assert.Equal(expected, shown);
    }

    [Fact]
    public void Every_link_inside_a_page_lands_on_a_heading_and_no_two_headings_share_an_anchor()
    {
        var (files, _) = Produce(PageMap(fixture: false), fixture: false);
        foreach (var (path, text) in files)
        {
            var anchors = Heading().Matches(text).Select(m => MarkdownReferenceTarget.Anchor(m.Groups[1].Value)).ToList();
            Assert.Equal(anchors.Distinct(StringComparer.Ordinal), anchors);
            Assert.All(LocalLink().Matches(text).Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal),
                link => Assert.True(anchors.Contains(link, StringComparer.Ordinal), $"{path} links to #{link}, which is no heading."));
        }
    }

    [Fact]
    public void A_page_says_who_may_call_what_to_send_and_what_comes_back()
    {
        var (files, _) = Produce(PageMap(fixture: false), fixture: false);
        var keys = Section(files[Pages + "management/keys.md"], "api_key.create");
        Assert.Contains("A console or CLI sign in with the role `developer` or higher", keys, StringComparison.Ordinal);
        Assert.Contains("a secret you can see only this once", keys, StringComparison.Ordinal);
        Assert.Contains("[`Idempotency-Key`](/docs/api/reference/#headers)", keys, StringComparison.Ordinal);

        var rows = Section(files[Pages + "client/rows.md"], "row.create");
        Assert.Contains("with the scope `database.write`. Guests may call it too", rows, StringComparison.Ordinal);
        Assert.Contains("[`db.unique_violation`](/docs/api/errors/#db.unique_violation)", rows, StringComparison.Ordinal);
        Assert.DoesNotContain("`auth.token_expired`", rows, StringComparison.Ordinal);
    }

    [Fact]
    public void Operations_no_sdk_wraps_are_shown_and_say_so()
    {
        var (files, _) = Produce(PageMap(fixture: false), fixture: false);
        Assert.Contains("upgrades to a WebSocket", files[Pages + "client/realtime.md"], StringComparison.Ordinal);
        var storage = files[Pages + "client/files.md"];
        Assert.Contains("a browser opens it with no headers", Section(storage, "file.serve"), StringComparison.Ordinal);
        Assert.Contains("resumable upload protocol", Section(storage, "upload.append"), StringComparison.Ordinal);
    }

    [Fact]
    public void Contract_text_adds_no_markup_to_a_page()
    {
        var document = FixtureDocument();
        Operation(document, "/v1/widgets", "get")["summary"] = "List <script>alert(1)</script> [here](https://example.com) | {now}.";
        var read = ContractReader.Read(document.ToJsonString(), FixtureEvents, FixtureErrors).Contract!;
        var (files, problems) = Produce(PageMap(fixture: true), contract: read);
        Assert.Empty(problems);
        var page = files[FixturePages + "client/shop.md"];
        Assert.DoesNotContain("<script>", page, StringComparison.Ordinal);
        Assert.Contains(@"&lt;script&gt;alert(1)&lt;/script&gt; \[here\](https://example.com) \| ", page, StringComparison.Ordinal);
    }

    [Fact]
    public void The_event_list_names_every_event_once_with_its_fields()
    {
        var (files, _) = Produce(PageMap(fixture: false), fixture: false);
        var page = files[Pages + "events.md"];
        Assert.Equal(ReadReal().Events.Select(e => e.Type).Order(StringComparer.Ordinal),
            EventRow().Matches(page).Select(m => m.Groups[1].Value).Order(StringComparer.Ordinal));
        Assert.Matches(@"\| `user\.deleted` \| .+ \| .*`user_id`", page);
    }

    [Theory]
    [InlineData("Set `expires_at` to end_it", @"Set `expires_at` to end\_it")]
    [InlineData("`a_b`, `c_d`.", "`a_b`, `c_d`.")]
    [InlineData("a `<b>` c", @"a \`&lt;b&gt;\` c")]
    [InlineData("a ` lone_tick", @"a \` lone\_tick")]
    [InlineData("`a|b`", @"\`a\|b\`")]
    [InlineData(null, "")]
    public void Code_spans_stay_code_and_the_rest_is_escaped(string? text, string expected) =>
        Assert.Equal(expected, MarkdownReferenceTarget.Text(text));

    [Fact]
    public void A_group_with_no_page_stops_the_run()
    {
        var (_, problems) = Produce(PageMap(fixture: true).Replace("[widget, gauge]", "[widget]", StringComparison.Ordinal));
        Says(problems, "The client group gauge has no page in the API reference.");
    }

    [Theory]
    [InlineData("[widget, gadget]", "[widget, gadget, gauge]", "The contract has no server group gauge.")]
    [InlineData("[widget, gauge]", "[widget, gauge, widget]", "Must be a name that is not in the list yet.")]
    [InlineData("path: server/shop", "path: client/shop", "The page client/shop appears twice.")]
    [InlineData("path: server/shop", "path: admin/shop", "admin/shop is not a page path")]
    [InlineData("path: server/shop", "path: server/../shop", "is not a page path")]
    [InlineData("Server API: shop", "Client API: shop", "The title Client API: shop appears twice.")]
    [InlineData("label: Gizmos", "label: 'Giz\"mos'", "must be one line with no double quote")]
    [InlineData("label: Gizmos", "lable: Gizmos", "Unknown key lable.")]
    [InlineData("[auth.required]", "[auth.unheard_of]", "The contract has no error code auth.unheard_of.")]
    [InlineData("version: 1", "version: 2", "version must be 1.")]
    [InlineData("gadget.get: api_key", "gadget.get: anyone", "Must be one of user, api_key, agent.")]
    [InlineData("gadget.get: api_key", "gadget.gone: api_key", "The contract has no client or server operation gadget.gone.")]
    [InlineData("gadget.get: api_key", "gadget.gone: api_key", "gadget.get needs a credential and no scope: say who may call it.")]
    public void A_wrong_map_is_refused(string from, string to, string text)
    {
        var map = PageMap(fixture: true);
        Assert.Contains(from, map, StringComparison.Ordinal);
        Says(Produce(map.Replace(from, to, StringComparison.Ordinal)).Problems, text);
    }

    [Theory]
    [InlineData("pages: [")]
    [InlineData("just words")]
    public void A_map_that_is_no_mapping_is_refused(string map) => Assert.NotEmpty(Produce(map).Problems);

    [Fact]
    public void A_missing_map_is_refused() => Says(Produce(null).Problems, "The API reference map is missing.");

    private static string Section(string page, string operation)
    {
        var start = page.IndexOf($"\n## {operation}\n", StringComparison.Ordinal);
        Assert.True(start >= 0, $"No section {operation}.");
        var end = page.IndexOf("\n## ", start + 4, StringComparison.Ordinal);
        return end < 0 ? page[start..] : page[start..end];
    }

    [GeneratedRegex(@"^## ([a-z_]+\.[a-z_]+)$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex OperationHeading();

    [GeneratedRegex(@"^\| `([a-z_.]+)` \|", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex EventRow();

    [GeneratedRegex("^#{2,3} (.+)$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex Heading();

    [GeneratedRegex(@"\]\(#([^)]+)\)", RegexOptions.CultureInvariant)]
    private static partial Regex LocalLink();
}
