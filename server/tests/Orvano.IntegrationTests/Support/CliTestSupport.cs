using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using static Orvano.IntegrationTests.AuthTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>A started CLI sign in as a test holds it: the device code to poll with and the code to approve.</summary>
public sealed record TestCliStart(string DeviceCode, string UserCode, JsonElement Body);

/// <summary>A CLI login a test minted through the device flow: the token and the exchange's body.</summary>
public sealed record TestCliLogin(string Token, JsonElement Body)
{
    public string SessionId => Body.GetProperty("session").GetProperty("id").GetString()!;
}

/// <summary>Helpers for the CLI device code sign in tests (spec 0031).</summary>
public static class CliTestSupport
{
    public const string ClientName = "orvano CLI on test";

    /// <summary><c>POST /v1/account/cli_logins</c>, from <paramref name="peer"/> when given.</summary>
    public static HttpRequestMessage StartCliLogin(string clientName = ClientName, string? peer = null) =>
        ApiTestHost.Request(HttpMethod.Post, "/v1/account/cli_logins", new { client_name = clientName }, peer: peer);

    /// <summary>Starts a CLI sign in and checks the <c>200</c>.</summary>
    public static async Task<TestCliStart> StartCliLoginAsync(this HttpClient client, CancellationToken cancellationToken, string clientName = ClientName, string? peer = null)
    {
        using var response = await client.SendAsync(StartCliLogin(clientName, peer), cancellationToken);
        var body = await JsonAsync(response, HttpStatusCode.OK, cancellationToken);
        return new TestCliStart(body.GetProperty("device_code").GetString()!, body.GetProperty("user_code").GetString()!, body);
    }

    /// <summary><c>POST /v1/account/cli_logins/exchange</c>.</summary>
    public static HttpRequestMessage Exchange(string deviceCode, string? peer = null) =>
        ApiTestHost.Request(HttpMethod.Post, "/v1/account/cli_logins/exchange", new { device_code = deviceCode }, peer: peer);

    /// <summary>The console's read of a request by its code.</summary>
    public static HttpRequestMessage LookUp(TestSession session, string userCode) =>
        Request(HttpMethod.Get, $"/v1/account/cli_logins/{Uri.EscapeDataString(userCode)}", session);

    /// <summary>The console's approve or deny (<paramref name="decision"/>) of a request, with the CSRF header.</summary>
    public static HttpRequestMessage Decide(TestSession session, string userCode, string decision = "approve") =>
        Request(HttpMethod.Post, $"/v1/account/cli_logins/{Uri.EscapeDataString(userCode)}/{decision}", session);

    /// <summary>Starts, approves as <paramref name="approver"/> and exchanges: a live CLI login.</summary>
    public static async Task<TestCliLogin> CliLoginAsync(this HttpClient client, TestSession approver, CancellationToken cancellationToken, string clientName = ClientName)
    {
        var started = await client.StartCliLoginAsync(cancellationToken, clientName);
        using (var approved = await client.SendAsync(Decide(approver, started.UserCode), cancellationToken))
        {
            await JsonAsync(approved, HttpStatusCode.OK, cancellationToken);
        }

        using var exchanged = await client.SendAsync(Exchange(started.DeviceCode), cancellationToken);
        var body = await JsonAsync(exchanged, HttpStatusCode.OK, cancellationToken);
        return new TestCliLogin(body.GetProperty("token").GetString()!, body);
    }

    /// <summary>A request signed with a CLI login token only: no cookie, no CSRF header.</summary>
    public static HttpRequestMessage WithCli(HttpMethod method, string path, string token, object? json = null, string? project = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (json is not null)
        {
            request.Content = JsonContent.Create(json);
        }

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (project is not null)
        {
            request.Headers.TryAddWithoutValidation(ProjectTestSupport.ProjectHeader, project);
        }

        return request;
    }
}
