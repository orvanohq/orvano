using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Core;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Helpers for the end user session tests (spec 0016).</summary>
public static class UserTestSupport
{
    /// <summary>The form every refresh token has (AC-2).</summary>
    public const string RefreshPattern = "^orr_[0-9a-hjkmnp-tv-z]{48}$";

    /// <summary>A host with the key and user probes, the pipeline steppable, and an optional clock.</summary>
    public static Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartWithUsersAsync(PostgresFixture postgres, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? more = null, TimeProvider? clock = null) =>
        StartAsync(postgres, cancellationToken, more, services =>
        {
            KeyProbes.Register(services);
            UserProbes.Register(services);
            if (clock is not null)
            {
                services.Replace(ServiceDescriptor.Singleton(clock));
            }
        });

    /// <summary>A project and a server key in it holding <c>auth.read</c> and <c>auth.write</c>.</summary>
    public static async Task<(string Project, string Key)> ProjectWithKeyAsync(this HttpClient client, TestSession admin, CancellationToken cancellationToken, string name = "Store")
    {
        var project = await client.CreateProjectIdAsync(admin, name, cancellationToken);
        var (_, key) = await client.CreateKeyAsync(admin, project, cancellationToken, [ApiScopes.AuthRead, ApiScopes.AuthWrite]);
        return (project, key);
    }

    /// <summary>Spec 0027: changes a user with a server key and answers the response.</summary>
    public static Task<HttpResponseMessage> UpdateUserAsync(this HttpClient client, string key, string project, string user, object body, CancellationToken cancellationToken) =>
        client.SendAsync(WithKey(HttpMethod.Patch, $"/v1/users/{user}", key, project, body), cancellationToken);

    /// <summary>Creates a user with a server key and answers the body.</summary>
    public static async Task<JsonElement> CreateUserAsync(this HttpClient client, string key, string project, CancellationToken cancellationToken, string? email = null) =>
        await JsonAsync(await client.SendAsync(WithKey(HttpMethod.Post, "/v1/users", key, project, new { email }), cancellationToken), HttpStatusCode.Created, cancellationToken);

    /// <summary>Creates a user and answers its ID.</summary>
    public static async Task<string> CreateUserIdAsync(this HttpClient client, string key, string project, CancellationToken cancellationToken, string? email = null) =>
        (await client.CreateUserAsync(key, project, cancellationToken, email)).GetProperty("id").GetString()!;

    /// <summary>Starts a session for a user with a server key and answers the token body.</summary>
    public static async Task<JsonElement> StartSessionAsync(this HttpClient client, string key, string project, string user, CancellationToken cancellationToken, object? body = null) =>
        await JsonAsync(await client.SendAsync(WithKey(HttpMethod.Post, $"/v1/users/{user}/sessions", key, project, body ?? new { }), cancellationToken), HttpStatusCode.Created, cancellationToken);

    /// <summary>Creates a user, starts a session, and answers the user ID and both tokens.</summary>
    public static async Task<TestUser> SignedInUserAsync(this HttpClient client, string key, string project, CancellationToken cancellationToken, string? email = null)
    {
        var user = await client.CreateUserIdAsync(key, project, cancellationToken, email);
        var tokens = await client.StartSessionAsync(key, project, user, cancellationToken);
        return new TestUser(user, tokens.GetProperty("session").GetProperty("id").GetString()!, tokens.GetProperty("access_token").GetString()!, tokens.GetProperty("refresh_token").GetString()!);
    }

    /// <summary>A request signed with a user's access token.</summary>
    public static HttpRequestMessage WithUser(HttpMethod method, string path, string? accessToken, string? project, object? json = null, string? peer = null) =>
        WithKey(method, path, accessToken, project, json, peer: peer);

    /// <summary>A refresh request: no credential, the project header and the token in the body.</summary>
    public static HttpRequestMessage Refresh(string project, string? refreshToken, string? peer = null) =>
        WithKey(HttpMethod.Post, "/v1/auth/sessions/refresh", null, project, new { refresh_token = refreshToken }, peer: peer);

    /// <summary>The password the end user tests sign up with (spec 0018). Test hosts leave the breach check off.</summary>
    public const string UserPassword = "plum orchard lantern 42";

    /// <summary>A request with no credential, only the project header: an anonymous <c>client</c> call.</summary>
    public static HttpRequestMessage Anonymous(HttpMethod method, string path, string? project, object? json = null, string? peer = null) =>
        WithKey(method, path, null, project, json, peer: peer);

    /// <summary>Signs up with an email and a password and answers the token body.</summary>
    public static async Task<JsonElement> SignUpAsync(this HttpClient client, string project, string email, CancellationToken cancellationToken, string password = UserPassword) =>
        await JsonAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project, new { email, password }), cancellationToken), HttpStatusCode.Created, cancellationToken);

    /// <summary>Signs in with an email and a password and answers the token body.</summary>
    public static async Task<JsonElement> SignInWithPasswordAsync(this HttpClient client, string project, string email, CancellationToken cancellationToken, string password = UserPassword) =>
        await JsonAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email, password }), cancellationToken), HttpStatusCode.Created, cancellationToken);

    /// <summary>Asks for a magic link (spec 0021) and answers the response.</summary>
    public static HttpRequestMessage SendMagicLink(string project, string email, object? createUser = null, string redirectUrl = EmailLinkTestSupport.AppUrl) =>
        Anonymous(HttpMethod.Post, "/v1/auth/magic_link", project, createUser is null ? new { email, redirect_url = redirectUrl } : new { email, redirect_url = redirectUrl, create_user = createUser });

    /// <summary>Asks for a passcode (spec 0021).</summary>
    public static HttpRequestMessage SendPasscode(string project, string email, object? createUser = null) =>
        Anonymous(HttpMethod.Post, "/v1/auth/passcode", project, createUser is null ? new { email } : new { email, create_user = createUser });

    /// <summary>Signs in with a magic link token (spec 0021).</summary>
    public static HttpRequestMessage MagicLinkSignIn(string project, string token, string? peer = null) =>
        Anonymous(HttpMethod.Post, "/v1/auth/magic_link/sign_in", project, new { token }, peer);

    /// <summary>Signs in with an email and a passcode (spec 0021).</summary>
    public static HttpRequestMessage PasscodeSignIn(string project, string email, string code, string? peer = null) =>
        Anonymous(HttpMethod.Post, "/v1/auth/passcode/sign_in", project, new { email, code }, peer);

    /// <summary>Signs in with a magic link token and answers the token body.</summary>
    public static async Task<JsonElement> SignInWithMagicLinkAsync(this HttpClient client, string project, string token, CancellationToken cancellationToken) =>
        await JsonAsync(await client.SendAsync(MagicLinkSignIn(project, token), cancellationToken), HttpStatusCode.Created, cancellationToken);

    /// <summary>Signs in with an email and a passcode and answers the token body.</summary>
    public static async Task<JsonElement> SignInWithPasscodeAsync(this HttpClient client, string project, string email, string code, CancellationToken cancellationToken) =>
        await JsonAsync(await client.SendAsync(PasscodeSignIn(project, email, code), cancellationToken), HttpStatusCode.Created, cancellationToken);

    /// <summary>The signed in user of a token body.</summary>
    public static TestUser UserOf(JsonElement tokens) =>
        new(tokens.GetProperty("user").GetProperty("id").GetString()!, tokens.GetProperty("session").GetProperty("id").GetString()!,
            tokens.GetProperty("access_token").GetString()!, tokens.GetProperty("refresh_token").GetString()!);

    /// <summary>The SHA-256 of a text, as the session row stores a refresh token's hash.</summary>
    public static byte[] Sha256(string text) => System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text));
}

/// <summary>A signed in end user: the user and session IDs and the two tokens.</summary>
public sealed record TestUser(string UserId, string SessionId, string AccessToken, string RefreshToken);

/// <summary>
/// <c>client</c> probes a user token may call (spec 0016, "Critical test scenarios"): one that echoes the caller and one
/// that writes a probe event. Hidden from the contract.
/// </summary>
public static class UserProbes
{
    public static void Register(IServiceCollection services) => services.AddV1Endpoints(Map);

    private static void Map(RouteGroupBuilder v1)
    {
        var users = v1.MapGroup("/test/users").ExcludeFromDescription();
        users.MapGet("/whoami", Whoami).WithSurface(ApiSurface.Client).RequiresNoScope().RequiresProject();
        users.MapPost("/write", WriteAsync).WithSurface(ApiSurface.Client).RequiresNoScope().RequiresProject();
        // Spec 0027: the request's end user claims, as feature 29 will read them.
        users.MapGet("/claims", (IEndUserClaims claims) => claims.Current is { } c
                ? Results.Ok(new { sub = c.UserId.ToString(), sid = c.SessionId.ToString(), labels = c.Labels })
                : Results.Text("null", "application/json"))
            .WithSurface(ApiSurface.Client).RequiresNoScope().RequiresProject();
    }

    private static IResult Whoami(ITenantContext tenant, HttpContext context) =>
        Results.Ok(new
        {
            actor_type = tenant.Actor.Type.ToString(),
            actor_id = tenant.Actor.Id,
            actor_name = tenant.Actor.Name,
            organization_id = tenant.OrganizationId?.ToString(),
            project_id = tenant.ProjectId?.ToString(),
            has_scopes = context.CallerScopesOf() is not null,
        });

    private static async Task<IResult> WriteAsync(ITenantContext tenant, NpgsqlDataSource database, IOutboxWriter outbox, TimeProvider time, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await outbox.WriteAsync(connection, transaction, PipelineProbes.Noted, tenant.OrganizationId, tenant.ProjectId, null, new ProbeNote("by user"), time.GetUtcNow(), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Ok(new { ok = true });
    }
}
