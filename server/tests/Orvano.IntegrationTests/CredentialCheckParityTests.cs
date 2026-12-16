using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Contracts;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Functions.CallKeys;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// Spec 0042, "Credential checks": every credential kind is checked by one method that the REST identify stage and the
/// realtime <see cref="ICredentialCheck"/> share, so each refusal answers the same code both ways.
/// </summary>
public sealed class CredentialCheckParityTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-2
    [Fact]
    public async Task Every_refusal_answers_the_same_code_over_rest_and_through_the_credential_check()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"]));
        var (other, otherKey) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"]), "Other");

        var user = await client.SignedInUserAsync(key, project, Cancel);
        var ended = await client.SignedInUserAsync(key, project, Cancel);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(WithUser(HttpMethod.Delete, "/v1/auth/session", ended.AccessToken, project), Cancel)).StatusCode);

        var (revokedBody, revokedKey) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.DatabaseRead], "Revoked");
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/api_keys/{revokedBody.GetProperty("id").GetString()}", admin, project), Cancel)).StatusCode);

        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["database.read"]);
        var (revokedAgentBody, revokedAgent) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["database.read"], "Revoked agent");
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/agent_tokens/{revokedAgentBody.GetProperty("id").GetString()}", admin, project), Cancel)).StatusCode);

        (string Token, string Project, string Code)[] cases =
        [
            (user.AccessToken, project, "ok"),
            (key, project, "ok"),
            (agent, project, "ok"),
            ("a.b.c", project, "auth.token_invalid"),
            (ended.AccessToken, project, "auth.session_ended"),
            ("ork_" + new string('2', 48), project, "api_key.invalid"),
            (revokedKey, project, "api_key.revoked"),
            (otherKey, project, "project.mismatch"),
            ("ora_" + new string('2', 48), project, "agent_token.invalid"),
            (revokedAgent, project, "agent_token.revoked"),

            // Spec 0062, AC-7: a function key is checked with no database read, the same way over REST and the socket.
            (await FunctionKeyAsync(host, owner, project, TimeSpan.FromMinutes(1)), project, "ok"),
            (await FunctionKeyAsync(host, owner, project, TimeSpan.FromMinutes(-1)), project, "auth.function_key_expired"),
            (Tampered(await FunctionKeyAsync(host, owner, project, TimeSpan.FromMinutes(1))), project, "auth.function_key_invalid"),
            ("orf_" + new string('A', 40), project, "auth.function_key_invalid"),
            (await FunctionKeyAsync(host, owner, other, TimeSpan.FromMinutes(1)), project, "project.mismatch"),
        ];

        foreach (var (token, inProject, code) in cases)
        {
            Assert.Equal((token[..4], code), (token[..4], await RestCodeAsync(client, token, inProject)));
            Assert.Equal((token[..4], code), (token[..4], await CheckCodeAsync(host, token, inProject)));
        }

        _ = other;
    }

    /// <summary>A function key for <paramref name="project"/> signed with the host's own keyed hash, expiring after <paramref name="life"/>.</summary>
    private static async Task<string> FunctionKeyAsync(OrvanoAppFactory host, string owner, string project, TimeSpan life)
    {
        var id = ProjectId.Parse(project, null);
        var organization = await TenancyTestHelpers.ScalarAsync<Guid>(owner, "SELECT organization_id FROM projects.projects WHERE id = $1", Cancel, id.Value);
        var key = new FunctionKey(OrganizationId.From(organization), id, FunctionId.New(), RunId.New(), 1, DateTimeOffset.UtcNow.Add(life), "hello");
        return key.Issue(host.Services.GetRequiredService<IKeyedHash>());
    }

    /// <summary>The key with one character of its signature changed.</summary>
    private static string Tampered(string key) => key[..^2] + (key[^2] == 'A' ? 'B' : 'A') + key[^1];

    private static async Task<string> RestCodeAsync(HttpClient client, string token, string project)
    {
        using var response = await client.SendAsync(WithKey(HttpMethod.Get, "/v1/db/default/notes", token, project), Cancel);
        if (response.IsSuccessStatusCode)
        {
            return "ok";
        }

        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel));
        return problem.RootElement.GetProperty("code").GetString()!;
    }

    private static async Task<string> CheckCodeAsync(OrvanoAppFactory host, string token, string project)
    {
        var check = host.Services.GetServices<ICredentialCheck>().SingleOrDefault(c => c.Owns(token));
        if (check is null)
        {
            return "auth.token_invalid";
        }

        var result = await check.CheckAsync(token, ProjectId.Parse(project, null), null, Cancel);
        return result.Credential is null ? result.RefusalCode! : "ok";
    }
}
