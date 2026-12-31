using System.Buffers.Text;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Secrets;

namespace Orvano.Modules.Sites.Setup;

/// <summary>The probe's nonce and its expected answer (spec 0091, AC-7 and AC-11).</summary>
internal static class SetupProbe
{
    /// <summary>The keyed hash purpose, used for nothing else.</summary>
    public const string Purpose = "setup.probe";

    /// <summary>The path prefix of the probe route.</summary>
    public const string PathPrefix = "/setup/probe/";

    public const int NonceBytes = 32;

    /// <summary>A nonce's length: 32 bytes as base64url without padding.</summary>
    public const int NonceLength = 43;

    public static string NewNonce() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(NonceBytes));

    public static string PathOf(string nonce) => PathPrefix + nonce;

    /// <summary>
    /// The answer to <paramref name="nonce"/>: the base64url keyed hash of its 32 decoded bytes, or null when it is not
    /// exactly 43 canonical base64url characters.
    /// </summary>
    public static string? Answer(IKeyedHash hash, string? nonce)
    {
        ArgumentNullException.ThrowIfNull(hash);
        if (nonce is not { Length: NonceLength } || !nonce.All(IsBase64Url))
        {
            return null;
        }

        var bytes = new byte[NonceBytes];
        try
        {
            if (!Base64Url.TryDecodeFromChars(nonce, bytes, out var written) || written != NonceBytes || Base64Url.EncodeToString(bytes) != nonce)
            {
                return null;
            }
        }
        catch (FormatException)
        {
            // Unused bits set in the last character: not a nonce this server made.
            return null;
        }

        return Base64Url.EncodeToString(hash.Compute(Purpose, bytes));
    }

    private static bool IsBase64Url(char c) => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_';
}

/// <summary>
/// <c>GET /setup/probe/{nonce}</c> (spec 0091, AC-11), outside <c>/v1</c> and the contract, mapped on the root so the
/// sites and custom domain host branches never reach it. Anonymous, no rate limit: it reads nothing and costs one HMAC
/// under a purpose used nowhere else, over data the caller chose. It answers <c>200</c> <c>text/plain</c> with the keyed
/// hash and <c>Cache-Control: no-store</c>, or <c>404</c> for anything but a 43 character base64url nonce.
/// </summary>
internal static class SetupProbeEndpoint
{
    public const string Route = SetupProbe.PathPrefix + "{nonce}";

    public static void Map(IEndpointRouteBuilder root) =>
        root.MapGet(Route, Handle).WithDisplayName("Setup check probe").ServedOnConsoleHost();

    private static IResult Handle(HttpContext context, string nonce, IKeyedHash hash)
    {
        context.Response.Headers.CacheControl = "no-store";
        return SetupProbe.Answer(hash, nonce) is { } answer
            ? Results.Text(answer, "text/plain", statusCode: StatusCodes.Status200OK)
            : Results.Text("not found", "text/plain", statusCode: StatusCodes.Status404NotFound);
    }
}
