using System.Buffers;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Wire.Json;

namespace Orvano.Modules.Ai.OAuth;

/// <summary>
/// <c>POST /oauth/register</c> (dynamic client registration, RFC 7591; spec 0063, AC-5, AC-7). Lenient: Orvano registers
/// its own grant, response type and auth method whatever else is asked, and says so in the answer. No event.
/// </summary>
internal static partial class RegisterEndpoint
{
    public const int MaxBodyBytes = 16 * 1024;
    public const int MaxRedirectUris = 10;

    public static async Task HandleAsync(HttpContext context, NpgsqlDataSource database, IOptionsMonitor<AiOptions> options, AiMetrics metrics,
        TimeProvider time, ILogger<RegisterEndpointLog> logger)
    {
        if (!await OAuthEndpoints.StartAsync(context, cors: true).ConfigureAwait(false))
        {
            return;
        }

        if (!HttpsGuard.Allows(context.Request))
        {
            await OAuthJson.ErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_request", "HTTPS is required.").ConfigureAwait(false);
            return;
        }

        var body = await OAuthBodies.ReadAsync(context, MaxBodyBytes).ConfigureAwait(false);
        if (body is null)
        {
            metrics.OAuthRegistration("invalid");
            await OAuthJson.ErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_client_metadata", $"The body is over {MaxBodyBytes} bytes.").ConfigureAwait(false);
            return;
        }

        var (error, description, name, redirectUris) = Parse(body);
        if (error is not null)
        {
            metrics.OAuthRegistration("invalid");
            await OAuthJson.ErrorAsync(context, StatusCodes.Status400BadRequest, error, description).ConfigureAwait(false);
            return;
        }

        var settings = options.CurrentValue.OAuth;
        var now = time.GetUtcNow();
        var address = context.Features.Get<RequestContextFeature>()?.ClientIp ?? context.Connection.RemoteIpAddress;
        (ClientStoreOutcome Outcome, OAuthClient? Client) stored;
        try
        {
            stored = await OAuthClients.RegisterAsync(database, name!, redirectUris!, address, settings.Registrations.MaxPerAddressPerHour, settings.Clients.MaxUnused,
                settings.RequestLifetime + settings.CodeLifetime, now, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception exception) when (OAuthEndpoints.IsOutage(exception))
        {
            await OAuthEndpoints.OutageAsync(context).ConfigureAwait(false);
            return;
        }

        if (stored.Client is not { } client)
        {
            metrics.OAuthRegistration("limited");
            await OAuthJson.ErrorAsync(context, StatusCodes.Status429TooManyRequests, "temporarily_unavailable",
                stored.Outcome == ClientStoreOutcome.AddressLimited ? "Too many clients registered from this address. Try again later." : "The server holds too many clients. Try again later.",
                retryAfterSeconds: 3600).ConfigureAwait(false);
            return;
        }

        metrics.OAuthRegistration("created");
        LogRegistered(logger, client.Id);
        await OAuthJson.WriteAsync(context, StatusCodes.Status201Created,
            new RegisteredClientBody(client.ClientId, now.ToUnixTimeSeconds(), client.Name, client.RedirectUris, ["authorization_code"], ["code"], "none"),
            OAuthJsonContext.Default.RegisteredClientBody).ConfigureAwait(false);
    }

    // AC-5: redirect_uris required (1 to 10, each passing AC-6); grant_types and response_types, when sent, must hold the
    // one value Orvano supports; everything else is ignored, never stored.
    internal static (string? Error, string? Description, string? Name, IReadOnlyList<string>? RedirectUris) Parse(byte[] body)
    {
        JsonDocument document;
        try
        {
            document = JsonText.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (JsonException)
        {
            return ("invalid_client_metadata", "The body is not JSON.", null, null);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return ("invalid_client_metadata", "The body is not a JSON object.", null, null);
            }

            if (!root.TryGetProperty("redirect_uris", out var uris) || uris.ValueKind != JsonValueKind.Array
                || uris.GetArrayLength() is 0 or > MaxRedirectUris
                || uris.EnumerateArray().Any(u => u.ValueKind != JsonValueKind.String || !RedirectUris.IsValid(u.GetString())))
            {
                return ("invalid_redirect_uri",
                    $"redirect_uris must hold 1 to {MaxRedirectUris} redirect URIs: https, http on localhost, 127.0.0.1 or [::1], or a private use scheme, with no fragment.",
                    null, null);
            }

            if (!HoldsWhenSent(root, "grant_types", "authorization_code"))
            {
                return ("invalid_client_metadata", "grant_types must contain authorization_code.", null, null);
            }

            if (!HoldsWhenSent(root, "response_types", "code"))
            {
                return ("invalid_client_metadata", "response_types must contain code.", null, null);
            }

            var name = root.TryGetProperty("client_name", out var given) && given.ValueKind == JsonValueKind.String ? ClientNames.Clean(given.GetString()) : null;
            return (null, null, name ?? ClientNames.Unnamed, [.. uris.EnumerateArray().Select(u => u.GetString()!).Distinct(StringComparer.Ordinal)]);
        }
    }

    private static bool HoldsWhenSent(JsonElement root, string member, string value) =>
        !root.TryGetProperty(member, out var list)
        || (list.ValueKind == JsonValueKind.Array && list.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.String && v.GetString() == value));

    [LoggerMessage(Level = LogLevel.Information, Message = "Registered the OAuth client {OAuthClientId}")]
    private static partial void LogRegistered(ILogger logger, Orvano.Wire.Ids.OAuthClientId oAuthClientId);
}

/// <summary>The log category of the OAuth registration.</summary>
internal sealed class RegisterEndpointLog;

/// <summary>Reads a request body with a cap.</summary>
internal static class OAuthBodies
{
    /// <summary>The body, or <see langword="null"/> when it is over <paramref name="limit"/> bytes.</summary>
    public static async Task<byte[]?> ReadAsync(HttpContext context, int limit)
    {
        var request = context.Request;
        if (request.ContentLength > limit)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        var chunk = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            int read;
            while ((read = await request.Body.ReadAsync(chunk, context.RequestAborted).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > limit)
                {
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }

        return buffer.ToArray();
    }
}
