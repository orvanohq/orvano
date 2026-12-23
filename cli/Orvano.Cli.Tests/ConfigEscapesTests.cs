using System.Globalization;
using System.Text.Json.Nodes;
using Orvano.Wire.Config;

namespace Orvano.Cli.Tests;

/// <summary>
/// <c>tools/fixtures/config/export/escapes.json</c> lists every UTF-16 code unit <see cref="ConfigExport.Write"/> writes
/// as an escape (spec 0098, AC-3). The console's own writer is checked against the same file, so the two write the same
/// bytes. A .NET upgrade that moves the encoder's Unicode table fails here: write the ranges this test computes to the
/// file and to <c>console/src/project-settings/export/config-json.ts</c>.
/// </summary>
public sealed class ConfigEscapesTests
{
    private static string Written(string text) => ConfigExport.Write(JsonValue.Create(text)!)[1..^2];

    [Fact]
    public void The_fixture_lists_every_code_unit_the_encoder_escapes()
    {
        var ranges = new JsonArray();
        var start = -1;
        for (var unit = 0; unit <= 0x10000; unit++)
        {
            // A lone surrogate is never text Postgres holds; a pair is always escaped (the next test).
            var escaped = unit < 0x10000 && (char.IsSurrogate((char)unit) || Written(((char)unit).ToString()) != ((char)unit).ToString());
            if (escaped && start < 0)
            {
                start = unit;
            }
            else if (!escaped && start >= 0)
            {
                ranges.Add($"{start.ToString("x4", CultureInfo.InvariantCulture)}-{(unit - 1).ToString("x4", CultureInfo.InvariantCulture)}");
                start = -1;
            }
        }

        var file = Path.Combine(ConfigFileTests.RepoRoot(), "tools", "fixtures", "config", "export", "escapes.json");
        Assert.Equal(JsonNode.Parse(File.ReadAllText(file))!.ToJsonString(), ranges.ToJsonString());
    }

    [Fact]
    public void Every_character_past_the_basic_plane_is_a_pair_of_upper_case_escapes()
    {
        for (var point = 0x10000; point <= 0x10FFFF; point += 7)
        {
            var text = char.ConvertFromUtf32(point);
            Assert.Equal($"\\u{(int)text[0]:X4}\\u{(int)text[1]:X4}", Written(text));
        }
    }
}
