using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Helpers for the agent token tests (spec 0033).</summary>
public static class AgentTestSupport
{
    /// <summary>The form every agent token has (AC-1).</summary>
    public const string TokenPattern = "^ora_[0-9a-hjkmnp-tv-z]{48}$";

    /// <summary>Issues an agent token through the API as <paramref name="session"/>, and answers its body and token.</summary>
    public static async Task<(JsonElement Body, string Token)> IssueAgentTokenAsync(this HttpClient client, TestSession session, string project, CancellationToken cancellationToken,
        string[]? scopes = null, string name = "Claude Code", long? expiresInSeconds = null, bool? dryRunOnly = null)
    {
        var body = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/agent_tokens", session, project,
            new { name, scopes = scopes ?? ["database.read"], expires_in_seconds = expiresInSeconds, dry_run_only = dryRunOnly }), cancellationToken), HttpStatusCode.Created, cancellationToken);
        return (body, body.GetProperty("token").GetString()!);
    }

    /// <summary>A request signed with an agent token, and nothing else.</summary>
    public static HttpRequestMessage AsAgent(HttpMethod method, string path, string? token, string? project = null, object? json = null, bool dryRun = false, string? peer = null) =>
        WithDryRun(KeyTestSupport.WithKey(method, path, token, project, json, peer: peer), dryRun);

    private static HttpRequestMessage WithDryRun(HttpRequestMessage request, bool dryRun)
    {
        if (dryRun)
        {
            request.Headers.TryAddWithoutValidation("Orvano-Dry-Run", "true");
        }

        return request;
    }
}
