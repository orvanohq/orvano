using System.Text.Json;
using Orvano.Infrastructure.Redaction;

namespace Orvano.UnitTests;

/// <summary>
/// Spec 0081, AC-15: the skills eval harness redacts with a TypeScript port of <see cref="CredentialPatterns"/>. Both this
/// test and <c>tools/skills-eval/test/redact.test.ts</c> run every case in <c>tools/fixtures/redaction/cases.json</c>, so
/// a change to the C# rules without the port (or the cases) fails here or there.
/// </summary>
public sealed class CredentialPatternsCasesTests
{
    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Orvano.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Could not find Orvano.slnx.");
    }

    private static List<(string Input, string Expected)> ReadCases()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "tools", "fixtures", "redaction", "cases.json")));
        return [.. document.RootElement.GetProperty("cases").EnumerateArray()
            .Select(item => (item.GetProperty("input").GetString()!, item.GetProperty("expected").GetString()!))];
    }

    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (var (input, expected) in ReadCases())
        {
            data.Add(input, expected);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Each_shared_case_redacts_to_its_expected_text(string input, string expected) =>
        Assert.Equal(expected, CredentialPatterns.Redact(input));

    [Fact]
    public void The_shared_cases_cover_every_secret_prefix()
    {
        var inputs = string.Join('\n', ReadCases().Select(c => c.Input));
        foreach (var prefix in CredentialPatterns.Prefixes)
        {
            Assert.Contains(prefix, inputs, StringComparison.Ordinal);
        }
    }
}
