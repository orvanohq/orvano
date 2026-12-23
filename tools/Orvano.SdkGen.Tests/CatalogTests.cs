using Orvano.SdkGen.Contract;
using static Orvano.SdkGen.Tests.TestContract;

namespace Orvano.SdkGen.Tests;

/// <summary>The two catalogs are read and checked on every run (spec 0015, AC-15).</summary>
public sealed class CatalogTests
{
    private static IReadOnlyList<ContractProblem> ReadCatalogs(string? events = null, string? errors = null) =>
        ContractReader.Read(FixtureOpenApi, events ?? FixtureEvents, errors ?? FixtureErrors).Problems;

    [Fact]
    public void The_real_catalogs_are_read()
    {
        var contract = ReadReal();

        Assert.NotEmpty(contract.Errors);
        Assert.NotEmpty(contract.Events);
        Assert.Equal(contract.Errors.Count, contract.Errors.Select(e => e.Code).Distinct().Count());
    }

    [Fact]
    public void Error_version_2_stops_the_run()
    {
        var problems = ReadCatalogs(errors: FixtureErrors.Replace("version: 1", "version: 2", StringComparison.Ordinal));

        Assert.Contains(problems, p => p.File == "contract/errors.yaml" && p.Pointer == "/version");
    }

    [Fact]
    public void Event_version_2_stops_the_run()
    {
        var problems = ReadCatalogs(events: FixtureEvents.Replace("version: 1", "version: 2", StringComparison.Ordinal));

        Assert.Contains(problems, p => p.File == "contract/events.yaml" && p.Pointer == "/version");
    }

    [Fact]
    public void A_duplicate_error_code_stops_the_run()
    {
        var errors = FixtureErrors.Replace("code: \"gadget.locked\"", "code: \"auth.required\"", StringComparison.Ordinal);

        var problems = ReadCatalogs(errors: errors);

        Assert.Contains(problems, p => p.File == "contract/errors.yaml" && p.Message == "The code auth.required appears twice.");
    }

    [Fact]
    public void A_duplicate_event_type_stops_the_run()
    {
        var events = FixtureEvents.Replace("type: \"widget.deleted\"", "type: \"widget.created\"", StringComparison.Ordinal);

        var problems = ReadCatalogs(events: events);

        Assert.Contains(problems, p => p.Pointer == "/events/1/type" && p.Message == "The event type widget.created appears twice.");
    }

    [Fact]
    public void An_error_without_docs_path_stops_the_run()
    {
        var errors = FixtureErrors.Replace("    docs_path: \"/docs/errors/#auth.required\"\n", "", StringComparison.Ordinal);

        var problems = ReadCatalogs(errors: errors);

        Assert.Contains(problems, p => p.Pointer == "/errors/0/docs_path" && p.Message == "docs_path is required.");
    }

    [Fact]
    public void An_event_payload_with_a_refused_keyword_stops_the_run()
    {
        var events = FixtureEvents.Replace(
            "        id:\n          type: \"string\"\n      required:\n        - \"id\"\n      additionalProperties: false",
            "        id:\n          type: \"string\"\n          allOf: []\n      required:\n        - \"id\"\n      additionalProperties: false",
            StringComparison.Ordinal);
        Assert.NotEqual(FixtureEvents, events);

        var problems = ReadCatalogs(events: events);

        Assert.Contains(problems, p => p.File == "contract/events.yaml" && p.Pointer == "/events/1/payload/properties/id/allOf");
    }

    [Fact]
    public void A_payload_property_named_like_a_keyword_is_accepted()
    {
        // The fixture's widget.created payload has properties named id and type.
        var contract = ReadFixture();

        Assert.Contains(contract.Events, e => e.Type == "widget.created");
    }

    [Fact]
    public void A_duplicate_key_in_a_catalog_stops_the_run()
    {
        var errors = FixtureErrors.Replace("    status: 401\n", "    status: 401\n    status: 402\n", StringComparison.Ordinal);

        var problems = ReadCatalogs(errors: errors);

        Assert.Contains(problems, p => p.File == "contract/errors.yaml" && p.Message.StartsWith("Not valid YAML", StringComparison.Ordinal));
    }

    [Fact]
    public void No_sdk_or_cli_target_holds_an_event_type()
    {
        var contract = ReadFixture();
        var (sets, problems) = GenerateCommand.Produce(contract, GenerateCommand.FixtureFolder, fixture: true, [], TestContract.Map(fixture: true), referenceText: TestContract.PageMap(fixture: true));

        Assert.Empty(problems);
        var text = string.Concat(sets.SelectMany(s => s.Files).Where(f => !f.Key.EndsWith("api-docs/events.md", StringComparison.Ordinal)).Select(f => f.Value));
        Assert.All(contract.Events, e => Assert.DoesNotContain(e.Type, text, StringComparison.Ordinal));
    }
}
