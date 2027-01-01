using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orvano.Contracts;

namespace Orvano.Modules.GitHub.Webhooks;

/// <summary>Checks a delivery's signature (spec 0066, AC-6): HMAC-SHA256 of the raw body, compared in constant time.</summary>
internal static partial class WebhookSignature
{
    /// <summary>Whether <paramref name="header"/> has the shape <c>sha256=</c> and 64 hex characters.</summary>
    public static bool IsWellFormed(string? header) => header is not null && HeaderPattern().IsMatch(header);

    /// <summary>Whether <paramref name="header"/> equals the HMAC of <paramref name="body"/> under <paramref name="secret"/>.</summary>
    public static bool Matches(string header, ReadOnlySpan<byte> body, string secret)
    {
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(secret);
        if (!IsWellFormed(header))
        {
            return false;
        }

        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body);
        var sent = Convert.FromHexString(header.AsSpan(7));
        return CryptographicOperations.FixedTimeEquals(expected, sent);
    }

    /// <summary>The header value for <paramref name="body"/> under <paramref name="secret"/> (tests and the stub).</summary>
    public static string Sign(ReadOnlySpan<byte> body, string secret) =>
        "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));

    [GeneratedRegex("^sha256=[0-9a-fA-F]{64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex HeaderPattern();
}

/// <summary>Whether a signed body is one its unsigned <c>X-GitHub-Event</c> header may name (spec 0101, AC-15).</summary>
internal static class WebhookBody
{
    /// <summary>The events that do something here must carry the fields only they have; any other event is ignored anyway.</summary>
    public static bool Fits(string eventName, JsonElement body) => eventName switch
    {
        "push" => Has(body, "ref") && Has(body, "after"),
        "pull_request" => Has(body, "pull_request") && Has(body, "number"),
        "ping" => Has(body, "zen"),
        _ => true,
    };

    private static bool Has(JsonElement body, string name) => body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out _);
}

/// <summary>What a verified <c>push</c> asks for (spec 0066, AC-7).</summary>
/// <param name="Push">The push to route, or null when it is ignored.</param>
/// <param name="Outcome"><c>accepted</c> with a push, else <c>ignored</c>, <c>stale</c> or <c>invalid</c>.</param>
internal sealed record PushReading(GitHubPush? Push, string Outcome);

/// <summary>Reads a verified <c>push</c> body into a <see cref="GitHubPush"/> (spec 0066, AC-7).</summary>
internal static partial class PushParser
{
    /// <summary>GitHub lists at most 20 commits in a push and may cut the file lists of larger ones.</summary>
    public const int MaxListedCommits = 20;

    /// <summary>A union of changed paths larger than this is treated as unknown.</summary>
    public const int MaxPaths = 20_000;

    private static readonly string[] MergeMessages =
        ["Merge pull request #", "Merge branch ", "Merge branches ", "Merge remote-tracking branch ", "Merge commit ", "Merge tag "];

    public static PushReading Read(JsonElement body, Guid deliveryId, DateTimeOffset receivedAt, TimeSpan maxAge)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return new PushReading(null, "invalid");
        }

        var reference = String(body, "ref");
        if (reference is null || !reference.StartsWith("refs/heads/", StringComparison.Ordinal) || reference.Length == "refs/heads/".Length)
        {
            return new PushReading(null, "ignored");
        }

        if (body.TryGetProperty("deleted", out var deleted) && deleted.ValueKind == JsonValueKind.True)
        {
            return new PushReading(null, "ignored");
        }

        var after = String(body, "after");
        if (after is null || !CommitPattern().IsMatch(after) || after.All(c => c == '0'))
        {
            return new PushReading(null, "ignored");
        }

        long? installationId = body.TryGetProperty("installation", out var installation) && installation.ValueKind == JsonValueKind.Object
            ? Source.GitHubSource.PositiveLong(installation, "id") : null;
        if (!body.TryGetProperty("repository", out var repository) || repository.ValueKind != JsonValueKind.Object)
        {
            return new PushReading(null, "ignored");
        }

        var repositoryId = Source.GitHubSource.PositiveLong(repository, "id");
        var fullName = String(repository, "full_name");
        if (installationId is null || repositoryId is null || !Source.RepositoryName.TryParse(fullName, out _, out _))
        {
            return new PushReading(null, "ignored");
        }

        if (!TryPushedAt(repository, out var pushedAt))
        {
            return new PushReading(null, "invalid");
        }

        if (pushedAt < receivedAt - maxAge)
        {
            return new PushReading(null, "stale");
        }

        var branch = reference["refs/heads/".Length..];
        return new PushReading(new GitHubPush(deliveryId, installationId.Value, repositoryId.Value, fullName!, branch, after, receivedAt, ChangedPaths(body)), "accepted");
    }

    /// <summary>
    /// The union of every commit's <c>added</c>, <c>modified</c> and <c>removed</c>, or null (unknown) when
    /// <c>commits</c> is empty or missing, <c>forced</c> or <c>created</c> is true, 20 or more commits are listed, a
    /// commit that is not a merge names no path (GitHub leaves the lists of a very large one empty), no commit names one,
    /// or the union passes <see cref="MaxPaths"/>. What a merge brings is listed in the same push, commit by commit.
    /// </summary>
    public static IReadOnlySet<string>? ChangedPaths(JsonElement body)
    {
        if (IsTrue(body, "forced") || IsTrue(body, "created"))
        {
            return null;
        }

        if (!body.TryGetProperty("commits", out var commits) || commits.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var count = commits.GetArrayLength();
        if (count is 0 or >= MaxListedCommits)
        {
            return null;
        }

        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var commit in commits.EnumerateArray())
        {
            if (commit.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var named = false;
            foreach (var list in new[] { "added", "modified", "removed" })
            {
                if (!commit.TryGetProperty(list, out var entries))
                {
                    continue;
                }

                if (entries.ValueKind != JsonValueKind.Array)
                {
                    return null;
                }

                foreach (var entry in entries.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.String)
                    {
                        return null;
                    }

                    named = true;
                    paths.Add(entry.GetString()!);
                    if (paths.Count > MaxPaths)
                    {
                        return null;
                    }
                }
            }

            if (!named && !IsMerge(commit))
            {
                return null;
            }
        }

        return paths.Count == 0 ? null : paths;
    }

    /// <summary>Whether the message starts as git or GitHub writes a merge commit's.</summary>
    private static bool IsMerge(JsonElement commit) =>
        commit.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
            && MergeMessages.Any(start => message.GetString()!.StartsWith(start, StringComparison.Ordinal));

    private static bool TryPushedAt(JsonElement repository, out DateTimeOffset pushedAt)
    {
        pushedAt = default;
        if (!repository.TryGetProperty("pushed_at", out var value))
        {
            return false;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var seconds) && seconds is > 0 and < 253_402_300_800)
        {
            pushedAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
            return true;
        }

        return value.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out pushedAt);
    }

    private static bool IsTrue(JsonElement body, string property) => body.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? String(JsonElement body, string property) =>
        body.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [GeneratedRegex("^[0-9a-f]{40}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex CommitPattern();
}
