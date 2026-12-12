using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Orvano.Modules.Ai.OAuth;

/// <summary>An OAuth error body (RFC 6749 section 5.2, RFC 7591 section 3.2.2).</summary>
internal sealed record OAuthErrorBody(string Error, string? ErrorDescription);

/// <summary>The protected resource metadata (RFC 9728, spec 0063 AC-1).</summary>
internal sealed record ResourceMetadataBody(
    string Resource, IReadOnlyList<string> AuthorizationServers, IReadOnlyList<string> ScopesSupported, IReadOnlyList<string> BearerMethodsSupported,
    string ResourceName, string ResourceDocumentation);

/// <summary>The authorization server metadata (RFC 8414, spec 0063 AC-2).</summary>
internal sealed record ServerMetadataBody(
    string Issuer, string AuthorizationEndpoint, string TokenEndpoint, string RegistrationEndpoint, IReadOnlyList<string> ScopesSupported,
    IReadOnlyList<string> ResponseTypesSupported, IReadOnlyList<string> ResponseModesSupported, IReadOnlyList<string> GrantTypesSupported,
    IReadOnlyList<string> TokenEndpointAuthMethodsSupported, IReadOnlyList<string> CodeChallengeMethodsSupported, bool ClientIdMetadataDocumentSupported,
    bool AuthorizationResponseIssParameterSupported, string ServiceDocumentation);

/// <summary>A registered client (RFC 7591 section 3.2.1, spec 0063 AC-5).</summary>
internal sealed record RegisteredClientBody(
    string ClientId, long ClientIdIssuedAt, string ClientName, IReadOnlyList<string> RedirectUris, IReadOnlyList<string> GrantTypes,
    IReadOnlyList<string> ResponseTypes, string TokenEndpointAuthMethod);

/// <summary>A token answer (RFC 6749 section 5.1, spec 0063 AC-14). No refresh token.</summary>
internal sealed record TokenBody(string AccessToken, string TokenType, long ExpiresIn, string Scope);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(OAuthErrorBody))]
[JsonSerializable(typeof(ResourceMetadataBody))]
[JsonSerializable(typeof(ServerMetadataBody))]
[JsonSerializable(typeof(RegisteredClientBody))]
[JsonSerializable(typeof(TokenBody))]
internal sealed partial class OAuthJsonContext : JsonSerializerContext;

/// <summary>Writes the answers of the routes outside <c>/v1</c> (spec 0063): OAuth JSON, never a problem.</summary>
internal static class OAuthJson
{
    /// <summary>A JSON answer with <c>Cache-Control: no-store</c>.</summary>
    public static Task WriteAsync<T>(HttpContext context, int status, T body, JsonTypeInfo<T> type, bool noStore = true)
    {
        var response = context.Response;
        response.StatusCode = status;
        if (noStore)
        {
            NoStore(response);
        }

        response.ContentType = "application/json";
        return JsonSerializer.SerializeAsync(response.Body, body, type, context.RequestAborted);
    }

    /// <summary>An OAuth error answer.</summary>
    public static Task ErrorAsync(HttpContext context, int status, string error, string? description, int? retryAfterSeconds = null)
    {
        if (retryAfterSeconds is { } seconds)
        {
            context.Response.Headers[HeaderNames.RetryAfter] = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return WriteAsync(context, status, new OAuthErrorBody(error, description), OAuthJsonContext.Default.OAuthErrorBody);
    }

    /// <summary>Sets <c>Cache-Control: no-store</c> and <c>Pragma: no-cache</c>.</summary>
    public static void NoStore(HttpResponse response)
    {
        response.Headers[HeaderNames.CacheControl] = "no-store";
        response.Headers[HeaderNames.Pragma] = "no-cache";
    }
}
