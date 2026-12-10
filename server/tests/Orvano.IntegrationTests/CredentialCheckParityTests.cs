using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Contracts;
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
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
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
        ];

        foreach (var (token, inProject, code) in cases)
        {
            Assert.Equal((token[..4], code), (token[..4], await RestCodeAsync(client, token, inProject)));
            Assert.Equal((token[..4], code), (token[..4], await CheckCodeAsync(host, token, inProject)));
        }

        _ = other;
    }

    private static async Task<string> RestCodeAsync(HttpClient client, string token, string project)
    {
        using var response = await client.SendAsync(WithKey(HttpMethod.Get, "/v1/db/notes", token, project), Cancel);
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
