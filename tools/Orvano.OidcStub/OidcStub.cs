using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Orvano.OidcStub;

/// <summary>The account the stub signs in as. A test sets it before it approves a sign in.</summary>
/// <param name="Subject">The <c>sub</c> claim.</param>
/// <param name="Email">The <c>email</c> claim, or <see langword="null"/> for none.</param>
/// <param name="EmailVerified">The <c>email_verified</c> claim.</param>
/// <param name="Name">Google's <c>name</c> claim, or Apple's first and last name in the <c>user</c> form field.</param>
public sealed record StubAccount(string Subject, string? Email, bool EmailVerified, string? Name);

/// <summary>What the stub's browser step answers: the request the browser would send to the callback.</summary>
/// <param name="Method"><c>GET</c> (Google) or <c>POST</c> (Apple's <c>form_post</c>).</param>
/// <param name="Url">The callback URL, with the query for a <c>GET</c>.</param>
/// <param name="Form">The form fields for a <c>POST</c>; empty for a <c>GET</c>.</param>
public sealed record StubCallback(string Method, string Url, IReadOnlyDictionary<string, string> Form);

/// <summary>One way the stub misbehaves, to test each check of Orvano's provider client.</summary>
public enum StubFault
{
    /// <summary>Behaves like the real provider.</summary>
    None,

    /// <summary>The discovery document answers <c>500</c>.</summary>
    DiscoveryDown,

    /// <summary>The token endpoint answers <c>400</c> <c>invalid_grant</c>.</summary>
    TokenEndpointError,

    /// <summary>The token endpoint never answers.</summary>
    Hang,

    /// <summary>The token endpoint sends its status and headers, then never the body.</summary>
    StalledBody,

    /// <summary>The token endpoint answers <c>429</c>.</summary>
    TokenEndpointLimited,

    /// <summary>The token endpoint answers <c>503</c>.</summary>
    TokenEndpointDown,

    /// <summary>The ID token is signed by a key the JWKS does not hold, under the published key ID.</summary>
    WrongSignature,

    /// <summary>The ID token names another issuer.</summary>
    WrongIssuer,

    /// <summary>The ID token names another audience.</summary>
    WrongAudience,

    /// <summary>The ID token expired an hour ago.</summary>
    Expired,

    /// <summary>The ID token carries another nonce.</summary>
    WrongNonce,

    /// <summary>The ID token carries no nonce.</summary>
    NoNonce,

    /// <summary>The ID token is signed with HS256.</summary>
    Hs256,

    /// <summary>The ID token is unsigned (<c>alg</c> <c>none</c>).</summary>
    AlgNone,
}

/// <summary>
/// A loopback OpenID provider standing in for Google (<c>/google</c>) and Apple (<c>/apple</c>), spec 0022. Each serves
/// discovery, JWKS, <c>/authorize</c> (approves at once as <see cref="Account"/>: a <c>303</c> for Google, an auto
/// submitting form for Apple's <c>form_post</c>) and <c>/token</c>, which checks the client, the Google secret or the
/// Apple client secret JWT, <c>redirect_uri</c> and the PKCE verifier, and answers an RS256 ID token.
/// </summary>
public sealed class OidcStub : IAsyncDisposable
{
    /// <summary>The Google path segment.</summary>
    public const string Google = "google";

    /// <summary>The Apple path segment.</summary>
    public const string Apple = "apple";

    private static readonly string[] ResponseTypes = ["code"];
    private static readonly string[] SubjectTypes = ["public", "pairwise"];
    private static readonly string[] SigningAlgorithms = ["RS256"];
    private static readonly string[] ChallengeMethods = ["S256"];

    private readonly WebApplication _app;
    private volatile RsaSecurityKey _signingKey;
    private readonly RsaSecurityKey _otherKey;
    private readonly ECDsa _appleKey;
    private readonly ConcurrentDictionary<string, IssuedCode> _codes = new(StringComparer.Ordinal);
    private int _tokenRequests;

    private OidcStub(WebApplication app)
    {
        _app = app;
        _signingKey = NewSigningKey();
        _otherKey = new RsaSecurityKey(RSA.Create(2048));
        _appleKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ApplePrivateKeyPem = _appleKey.ExportPkcs8PrivateKeyPem();
    }

    /// <summary>Where the stub listens, such as <c>http://127.0.0.1:51234</c>, with no trailing slash.</summary>
    public string BaseUrl { get; private set; } = "";

    /// <summary>The Google client ID the stub accepts.</summary>
    public string GoogleClientId { get; init; } = "stub-google-client.apps.example.com";

    /// <summary>The Google client secret the stub accepts.</summary>
    public string GoogleClientSecret { get; init; } = "stub-google-secret";

    /// <summary>The Apple Services ID the stub accepts.</summary>
    public string AppleClientId { get; init; } = "com.example.stub.signin";

    /// <summary>The Apple team ID the client secret JWT must carry as <c>iss</c>.</summary>
    public string AppleTeamId { get; init; } = "STUBTEAM01";

    /// <summary>The Apple key ID the client secret JWT must carry as <c>kid</c>.</summary>
    public string AppleKeyId { get; init; } = "STUBKEY001";

    /// <summary>The Apple private key (PKCS#8 PEM, P-256) to save as <c>apple_private_key</c>.</summary>
    public string ApplePrivateKeyPem { get; }

    /// <summary>The account the next approval signs in as.</summary>
    public StubAccount Account { get; set; } = new("stub-subject-1", "person@example.com", true, "Stub Person");

    /// <summary>How the stub misbehaves; <see cref="StubFault.None"/> by default.</summary>
    public StubFault Fault { get; set; }

    /// <summary>When set, a token request waits for it after its code is used up and before its answer is sent.</summary>
    public Task? TokenHold { get; set; }

    /// <summary>The clock the ID token times come from; set it to the host's clock when a test moves time.</summary>
    public TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>How many token requests the stub received.</summary>
    public int TokenRequests => Volatile.Read(ref _tokenRequests);

    /// <summary>The form of the last token request, for tests that check what Orvano sent.</summary>
    public IReadOnlyDictionary<string, string>? LastTokenRequest { get; private set; }

    /// <summary>Starts the stub on <c>127.0.0.1</c>, on <paramref name="port"/> or a free one when 0.</summary>
    public static async Task<OidcStub> StartAsync(int port = 0, CancellationToken cancellationToken = default)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, port));
        var app = builder.Build();
        var stub = new OidcStub(app);
        stub.Map(app);
        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        stub.BaseUrl = address.TrimEnd('/');
        return stub;
    }

    /// <summary>The provider's issuer, such as <c>http://127.0.0.1:51234/google</c>.</summary>
    public string Issuer(string provider) => $"{BaseUrl}/{provider}";

    /// <summary>The provider's discovery URL, to set as <c>Auth:OAuth:{Provider}:DiscoveryUrl</c>.</summary>
    public string DiscoveryUrl(string provider) => $"{Issuer(provider)}/.well-known/openid-configuration";

    /// <summary>
    /// The browser step: takes the <c>authorization_url</c> Orvano answered, approves as <see cref="Account"/> (or
    /// cancels) and answers the request the browser would send back to Orvano's callback.
    /// </summary>
    public StubCallback Approve(string authorizationUrl, bool cancel = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(authorizationUrl);
        var uri = new Uri(authorizationUrl);
        var provider = uri.AbsolutePath.Trim('/').Split('/')[0];
        var query = QueryHelpers.ParseQuery(uri.Query).ToDictionary(p => p.Key, p => p.Value.ToString(), StringComparer.Ordinal);
        return Authorize(provider, query, cancel);
    }

    /// <summary>Replaces the signing key, as a provider's key rotation does: the JWKS holds only the new key, under a new ID.</summary>
    public void RotateSigningKey() => _signingKey = NewSigningKey();

    /// <inheritdoc />
    /// <summary>
    /// Mints an ID token as Google's or Apple's native sign in sheet would (spec 0025, AC-9): signed RS256 with the key
    /// the JWKS serves (or as <see cref="Fault"/> says), for <paramref name="audience"/>, carrying
    /// <paramref name="nonceHash"/> as its <c>nonce</c> claim, valid for <paramref name="lifetime"/> (one hour by default).
    /// </summary>
    public string IssueIdToken(string provider, string audience, string? nonceHash, StubAccount? account = null, TimeSpan? lifetime = null)
    {
        if (!IsProvider(provider))
        {
            throw new ArgumentException("The provider is google or apple.", nameof(provider));
        }

        return IdToken(new IssuedCode(provider, audience, "", null, nonceHash, account ?? Account), lifetime ?? TimeSpan.FromHours(1));
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
        _signingKey.Rsa.Dispose();
        _otherKey.Rsa.Dispose();
        _appleKey.Dispose();
    }

    private void Map(WebApplication app)
    {
        app.MapGet("/{provider}/.well-known/openid-configuration", (string provider) =>
        {
            if (!IsProvider(provider))
            {
                return Results.NotFound();
            }

            if (Fault == StubFault.DiscoveryDown)
            {
                return Results.StatusCode(StatusCodes.Status500InternalServerError);
            }

            var issuer = Issuer(provider);
            return Json(new Dictionary<string, object>
            {
                ["issuer"] = issuer,
                ["authorization_endpoint"] = $"{issuer}/authorize",
                ["token_endpoint"] = $"{issuer}/token",
                ["jwks_uri"] = $"{issuer}/jwks",
                ["response_types_supported"] = ResponseTypes,
                ["subject_types_supported"] = SubjectTypes,
                ["id_token_signing_alg_values_supported"] = SigningAlgorithms,
                ["code_challenge_methods_supported"] = ChallengeMethods,
            });
        });

        app.MapGet("/{provider}/jwks", (string provider) =>
        {
            if (!IsProvider(provider))
            {
                return Results.NotFound();
            }

            var key = _signingKey;
            var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(key.Rsa.ExportParameters(false)) { KeyId = key.KeyId });
            return Json(new Dictionary<string, object>
            {
                ["keys"] = new[] { new Dictionary<string, object> { ["kty"] = "RSA", ["use"] = "sig", ["alg"] = "RS256", ["kid"] = key.KeyId, ["n"] = jwk.N, ["e"] = jwk.E } },
            });
        });

        app.MapGet("/{provider}/authorize", (string provider, HttpContext context) =>
        {
            var query = context.Request.Query.ToDictionary(p => p.Key, p => p.Value.ToString(), StringComparer.Ordinal);
            var callback = Authorize(provider, query, cancel: query.ContainsKey("stub_cancel"));
            if (callback.Method == HttpMethods.Get)
            {
                // A 303, as the class comment says and the SDK suites expect (Results.Redirect would send a 302).
                context.Response.Headers.Location = callback.Url;
                return Results.StatusCode(StatusCodes.Status303SeeOther);
            }

            // Apple's form_post: a page that posts the fields to the callback at once.
            var html = new StringBuilder("<!doctype html><html><body onload=\"document.forms[0].submit()\"><form method=\"post\" action=\"")
                .Append(HtmlEncoder.Default.Encode(callback.Url)).Append("\">");
            foreach (var (name, value) in callback.Form)
            {
                html.Append("<input type=\"hidden\" name=\"").Append(HtmlEncoder.Default.Encode(name)).Append("\" value=\"")
                    .Append(HtmlEncoder.Default.Encode(value)).Append("\">");
            }

            html.Append("<noscript><button type=\"submit\">Continue</button></noscript></form></body></html>");
            return Results.Content(html.ToString(), "text/html; charset=utf-8");
        });

        app.MapPost("/{provider}/token", TokenAsync);

        // Spec 0025, AC-9: a native sheet's ID token for the SDK suites, from the form fields aud, nonce (the hash the
        // sheet would be given) and optionally sub, email, email_verified and name.
        app.MapPost("/{provider}/native_token", async (string provider, HttpContext context) =>
        {
            if (!IsProvider(provider))
            {
                return Results.NotFound();
            }

            var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
            string? Field(string name) => form.TryGetValue(name, out var value) && value.ToString().Length > 0 ? value.ToString() : null;
            if (Field("aud") is not { } audience)
            {
                return Error("invalid_request");
            }

            var account = new StubAccount(Field("sub") ?? Account.Subject, Field("email") ?? Account.Email,
                Field("email_verified") is { } verified ? verified == "true" : Account.EmailVerified, Field("name") ?? Account.Name);
            return Json(new Dictionary<string, string> { ["id_token"] = IssueIdToken(provider, audience, Field("nonce"), account) });
        });
    }

    private StubCallback Authorize(string provider, Dictionary<string, string> query, bool cancel)
    {
        if (!IsProvider(provider))
        {
            throw new InvalidOperationException($"The stub knows only {Google} and {Apple}, not {provider}.");
        }

        var redirect = Required(query, "redirect_uri");
        var state = Required(query, "state");
        var clientId = Required(query, "client_id");
        if (clientId != ClientIdOf(provider))
        {
            throw new InvalidOperationException($"The stub's {provider} client is {ClientIdOf(provider)}, not {clientId}.");
        }

        var apple = provider == Apple;
        if (apple && query.GetValueOrDefault("response_mode") != "form_post")
        {
            throw new InvalidOperationException("Apple asks for scopes only with response_mode=form_post.");
        }

        var fields = new Dictionary<string, string>(StringComparer.Ordinal) { ["state"] = state };
        if (cancel)
        {
            fields["error"] = apple ? "user_cancelled_authorize" : "access_denied";
        }
        else
        {
            var code = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(24));
            _codes[code] = new IssuedCode(provider, clientId, redirect, query.GetValueOrDefault("code_challenge"), query.GetValueOrDefault("nonce"), Account);
            fields["code"] = code;
            if (apple && Account.Name is { } name)
            {
                var parts = name.Split(' ', 2);
                fields["user"] = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["name"] = new Dictionary<string, string?> { ["firstName"] = parts[0], ["lastName"] = parts.Length > 1 ? parts[1] : null },
                    ["email"] = Account.Email,
                });
            }
        }

        return apple
            ? new StubCallback(HttpMethods.Post, redirect, fields)
            : new StubCallback(HttpMethods.Get, QueryHelpers.AddQueryString(redirect, fields!), new Dictionary<string, string>());
    }

    private async Task<IResult> TokenAsync(string provider, HttpContext context)
    {
        Interlocked.Increment(ref _tokenRequests);
        if (!IsProvider(provider) || !context.Request.HasFormContentType)
        {
            return Error("invalid_request");
        }

        var form = (await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false))
            .ToDictionary(p => p.Key, p => p.Value.ToString(), StringComparer.Ordinal);
        LastTokenRequest = form;
        if (Fault == StubFault.Hang)
        {
            await Task.Delay(Timeout.Infinite, context.RequestAborted).ConfigureAwait(false);
        }

        if (Fault == StubFault.StalledBody)
        {
            context.Response.ContentType = "application/json";
            await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
            await Task.Delay(Timeout.Infinite, context.RequestAborted).ConfigureAwait(false);
        }

        if (Fault is StubFault.TokenEndpointLimited or StubFault.TokenEndpointDown)
        {
            return Results.StatusCode(Fault == StubFault.TokenEndpointLimited ? StatusCodes.Status429TooManyRequests : StatusCodes.Status503ServiceUnavailable);
        }

        if (Fault == StubFault.TokenEndpointError)
        {
            return Error("invalid_grant");
        }

        if (form.GetValueOrDefault("grant_type") != "authorization_code"
            || !_codes.TryRemove(form.GetValueOrDefault("code") ?? "", out var issued)
            || issued.Provider != provider
            || form.GetValueOrDefault("client_id") != issued.ClientId
            || form.GetValueOrDefault("redirect_uri") != issued.RedirectUri)
        {
            return Error("invalid_grant");
        }

        if (issued.CodeChallenge is { } challenge
            && (form.GetValueOrDefault("code_verifier") is not { } verifier
                || Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))) != challenge))
        {
            return Error("invalid_grant");
        }

        if (!await ClientAuthenticatesAsync(provider, form.GetValueOrDefault("client_secret")).ConfigureAwait(false))
        {
            return Error("invalid_client");
        }

        if (TokenHold is { } hold)
        {
            await hold.WaitAsync(context.RequestAborted).ConfigureAwait(false);
        }

        return Json(new Dictionary<string, object>
        {
            ["access_token"] = "stub-access-" + Guid.NewGuid().ToString("N"),
            ["token_type"] = "Bearer",
            ["expires_in"] = 3600,
            ["id_token"] = IdToken(issued),
        });
    }

    private async Task<bool> ClientAuthenticatesAsync(string provider, string? secret)
    {
        if (secret is null)
        {
            return false;
        }

        if (provider == Google)
        {
            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(GoogleClientSecret));
        }

        // Apple: an ES256 JWT from the team, about the Services ID, for Apple's issuer, under the key ID.
        var publicKey = ECDsa.Create(_appleKey.ExportParameters(false));
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(secret, new TokenValidationParameters
        {
            ValidIssuer = AppleTeamId,
            ValidAudience = Issuer(Apple),
            IssuerSigningKey = new ECDsaSecurityKey(publicKey) { KeyId = AppleKeyId },
            ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
            TryAllIssuerSigningKeys = false,
            ClockSkew = TimeSpan.FromMinutes(1),
            LifetimeValidator = (notBefore, expires, _, _) =>
            {
                var now = Clock.GetUtcNow().UtcDateTime;
                return expires is { } end && end > now && (notBefore is null || notBefore <= now.AddMinutes(1));
            },
        }).ConfigureAwait(false);
        return result.IsValid
            && result.SecurityToken is JsonWebToken token
            && token.Kid == AppleKeyId
            && token.Subject == AppleClientId;
    }

    private string IdToken(IssuedCode issued, TimeSpan? lifetime = null)
    {
        var now = Clock.GetUtcNow();
        var issuedAt = Fault == StubFault.Expired ? now.AddHours(-2) : now;
        var valid = lifetime ?? TimeSpan.FromHours(1);
        var claims = new Dictionary<string, object>
        {
            ["iss"] = Fault == StubFault.WrongIssuer ? "https://issuer.example.com" : Issuer(issued.Provider),
            ["aud"] = Fault == StubFault.WrongAudience ? "someone-else" : issued.ClientId,
            ["sub"] = issued.Account.Subject,
            ["iat"] = issuedAt.ToUnixTimeSeconds(),
            ["exp"] = issuedAt.Add(valid).ToUnixTimeSeconds(),
        };
        if (issued.Account.Email is { } email)
        {
            claims["email"] = email;

            // Apple sends email_verified as a string, Google as a boolean.
            claims["email_verified"] = issued.Provider == Apple ? (issued.Account.EmailVerified ? "true" : "false") : issued.Account.EmailVerified;
        }

        if (issued.Provider == Google && issued.Account.Name is { } name)
        {
            claims["name"] = name;
        }

        if (Fault != StubFault.NoNonce && issued.Nonce is { } nonce)
        {
            claims["nonce"] = Fault == StubFault.WrongNonce ? "another-nonce" : nonce;
        }

        if (Fault == StubFault.AlgNone)
        {
            return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(JsonSerializer.Serialize(claims));
        }

        var key = _signingKey;
        SigningCredentials credentials = Fault switch
        {
            StubFault.WrongSignature => new SigningCredentials(new RsaSecurityKey(_otherKey.Rsa) { KeyId = key.KeyId }, SecurityAlgorithms.RsaSha256),
            StubFault.Hs256 => new SigningCredentials(new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32)) { KeyId = key.KeyId }, SecurityAlgorithms.HmacSha256),
            _ => new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
        };
        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
        {
            Claims = claims,
            SigningCredentials = credentials,
        });
    }

    private static RsaSecurityKey NewSigningKey() => new(RSA.Create(2048)) { KeyId = "stub-rsa-" + Guid.NewGuid().ToString("N")[..8] };

    private string ClientIdOf(string provider) => provider == Google ? GoogleClientId : AppleClientId;

    private static bool IsProvider(string provider) => provider is Google or Apple;

    private static string Required(Dictionary<string, string> query, string name) =>
        query.TryGetValue(name, out var value) && value.Length > 0 ? value : throw new InvalidOperationException($"The authorization URL has no {name}.");

    private static IResult Json(object body) => Results.Text(JsonSerializer.Serialize(body), "application/json");

    private static IResult Error(string error) =>
        Results.Text(JsonSerializer.Serialize(new Dictionary<string, string> { ["error"] = error }), "application/json", statusCode: StatusCodes.Status400BadRequest);

    private sealed record IssuedCode(string Provider, string ClientId, string RedirectUri, string? CodeChallenge, string? Nonce, StubAccount Account);
}
