using System.Text.Json;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>The TypeID codec and the prefix registry (spec 0005, AC-1, AC-2, AC-4).</summary>
public sealed class OrvanoIdTests
{
    // Vectors from the TypeID specification (github.com/jetify-com/typeid, spec/valid.yml).
    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000001", "00000000000000000000000001")]
    [InlineData("00000000-0000-0000-0000-00000000000a", "0000000000000000000000000a")]
    [InlineData("00000000-0000-0000-0000-000000000010", "0000000000000000000000000g")]
    [InlineData("00000000-0000-0000-0000-000000000020", "00000000000000000000000010")]
    [InlineData("ffffffff-ffff-ffff-ffff-ffffffffffff", "7zzzzzzzzzzzzzzzzzzzzzzzzz")]
    [InlineData("01890a5d-ac96-774b-bcce-b302099a8057", "01h455vb4pex5vsknk084sn02q")]
    public void Encodes_and_decodes_the_typeid_vectors(string uuid, string suffix)
    {
        var id = ProjectId.From(Guid.Parse(uuid));

        Assert.Equal("prj_" + suffix, id.ToString());
        Assert.Equal(suffix, OrvanoId.FormatSuffix(id.Value));
        Assert.Equal(id, OrvanoId.Parse<ProjectId>("prj_" + suffix));
    }

    [Fact]
    public void A_new_id_round_trips_and_is_a_uuid_v7()
    {
        var id = ProjectId.New();

        Assert.Equal(7, id.Value.Version);
        Assert.Matches("^prj_[0-7][0-9a-hjkmnp-tv-z]{25}$", id.ToString());
        Assert.Equal(id, OrvanoId.Parse<ProjectId>(id.ToString()));
    }

    [Fact]
    public async Task Ids_made_a_millisecond_apart_sort_in_creation_order_as_text_and_as_uuid_bytes()
    {
        var ids = new List<EventId>();
        for (var i = 0; i < 5; i++)
        {
            ids.Add(EventId.New());
            await Task.Delay(2, TestContext.Current.CancellationToken);
        }

        Assert.Equal(ids.Select(i => i.ToString()), ids.Select(i => i.ToString()).Order(StringComparer.Ordinal));

        // Postgres compares uuid as its 16 big endian bytes.
        var bytes = ids.Select(i => Convert.ToHexString(i.Value.ToByteArray(bigEndian: true))).ToList();
        Assert.Equal(bytes, bytes.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("prj_00000000000000000000000000")] // the zero value
    [InlineData("prj_80000000000000000000000000")] // first character above 7
    [InlineData("PRJ_01h455vb4pex5vsknk084sn02q")] // uppercase prefix
    [InlineData("prj_01H455VB4PEX5VSKNK084SN02Q")] // uppercase suffix
    [InlineData("prj_01h455vb4pex5vsknk084sn02")] // short
    [InlineData("prj_01h455vb4pex5vsknk084sn02qq")] // long
    [InlineData(" prj_01h455vb4pex5vsknk084sn02q")] // no trimming
    [InlineData("prj-01h455vb4pex5vsknk084sn02q")] // wrong separator
    [InlineData("prj_01h455vb4pex5vsknk084sn0iq")] // i is not in the alphabet
    [InlineData("zzz_01h455vb4pex5vsknk084sn02q")] // unknown prefix
    [InlineData("")]
    [InlineData(null)]
    public void Invalid_text_is_refused_as_invalid(string? text)
    {
        Assert.False(OrvanoId.TryParse<ProjectId>(text, out _, out var error));
        Assert.Equal(IdParseFailure.Invalid, error.Failure);
        Assert.Equal("prj", error.Expected.Prefix);
        Assert.False(ProjectId.TryParse(text, null, out _));
    }

    [Fact]
    public void A_well_formed_id_of_another_kind_is_refused_as_the_wrong_type()
    {
        var key = ApiKeyId.New().ToString();

        Assert.False(OrvanoId.TryParse<ProjectId>(key, out _, out var error));
        Assert.Equal(IdParseFailure.WrongType, error.Failure);
        Assert.Equal("key", error.Found?.Prefix);
        Assert.Equal("Expected a project ID (prj_...), got an API key ID (key_...).", error.Describe());
    }

    [Theory]
    [InlineData("ork_01h455vb4pex5vsknk084sn02q")]
    [InlineData("ora_anything")]
    [InlineData("orr_anything")]
    [InlineData("ore_anything")]
    [InlineData("orc_anything")]
    [InlineData("orl_anything")]
    public void A_secret_is_flagged_and_never_described_with_its_value(string text)
    {
        Assert.False(OrvanoId.TryParse<ProjectId>(text, out _, out var error));
        Assert.Equal(IdParseFailure.Invalid, error.Failure);
        Assert.True(error.LooksLikeSecret);
        Assert.DoesNotContain(text, error.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void From_refuses_the_zero_uuid() =>
        Assert.Throws<ArgumentException>(() => ProjectId.From(Guid.Empty));

    [Fact]
    public void The_registry_holds_exactly_the_known_types_with_unique_prefixes_and_no_secret_prefix()
    {
        string[] expected = ["org", "acc", "mem", "ses", "prj", "plt", "key", "agt", "usr", "aud", "evt", "req", "job", "sch", "inv", "sgk", "uss", "idn", "eml", "mig", "bkt", "fil", "upl", "tpc", "snd", "tpl", "whk", "msg", "fnc", "bld", "apr", "dpl", "oac", "run", "trg", "sit", "sdp", "dom", "bkp", "rst", "dbs"];

        Assert.Equal(expected, OrvanoId.Kinds.Select(k => k.Prefix));
        Assert.Equal(OrvanoId.Kinds.Count, OrvanoId.Kinds.Select(k => k.Prefix).Distinct(StringComparer.Ordinal).Count());
        Assert.DoesNotContain(OrvanoId.Kinds, k => OrvanoId.SecretPrefixes.Contains(k.Prefix));
        Assert.All(OrvanoId.Kinds, k => Assert.Matches("^[a-z]{3}$", k.Prefix));
    }

    [Fact]
    public void Every_id_type_in_wire_is_in_the_registry()
    {
        var idTypes = typeof(OrvanoId).Assembly.GetTypes()
            .Where(t => t.IsValueType && t.GetInterfaces().Any(i => i == typeof(IOrvanoId)))
            .ToHashSet();

        Assert.Equal(idTypes.OrderBy(t => t.Name), OrvanoId.Kinds.Select(k => k.ClrType).OrderBy(t => t.Name));
    }

    [Fact]
    public void Ids_travel_in_json_as_the_prefixed_string_through_the_source_generated_context()
    {
        var created = new ProjectCreated(ProjectId.New(), OrganizationId.New(), "Shop");

        var json = JsonSerializer.Serialize(created, OrvanoJsonContext.Default.ProjectCreated);

        Assert.Equal($$"""{"project_id":"{{created.ProjectId}}","organization_id":"{{created.OrganizationId}}","name":"Shop"}""", json);
        Assert.Equal(created, JsonSerializer.Deserialize(json, OrvanoJsonContext.Default.ProjectCreated));
    }

    [Theory]
    [InlineData("\"key_01h455vb4pex5vsknk084sn02q\"")]
    [InlineData("\"prj_00000000000000000000000000\"")]
    [InlineData("42")]
    public void Json_refuses_a_value_that_is_not_the_expected_id(string json) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, OrvanoJsonContext.Default.ProjectId));

    [Fact]
    public void Actor_types_travel_as_their_lowercase_names()
    {
        var json = JsonSerializer.Serialize(new Actor(ActorType.ApiKey, Guid.Empty, null), OrvanoJsonContext.Default.Actor);

        Assert.Contains("\"type\":\"api_key\"", json, StringComparison.Ordinal);
        Assert.All(Enum.GetValues<ActorType>(), type => Assert.Equal(type, ActorTypeNames.FromName(type.ToName())));
    }
}
