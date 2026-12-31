using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Secrets;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Auth.OAuth;

/// <summary>A change to one of the project's sign in providers. Send only the fields to change; the first save needs the provider's required ones.</summary>
internal sealed class UpdateOAuthProviderRequest
{
    /// <summary>Whether users can sign in with the provider. <see langword="true"/> on the first save when left out.</summary>
    public Optional<bool?> Enabled { get; init; }

    /// <summary>The Google client ID, or the Apple Services ID: 1 to 255 visible characters. Required on the first save.</summary>
    public Optional<string?> ClientId { get; init; }

    /// <summary>Google only: the client secret, 1 to 512 characters. Required on the first save; never returned.</summary>
    public Optional<SecretValue?> ClientSecret { get; init; }

    /// <summary>Apple only: your team ID, 10 capital letters or digits. Required on the first save.</summary>
    public Optional<string?> AppleTeamId { get; init; }

    /// <summary>Apple only: the Sign in with Apple key's ID, 10 capital letters or digits. Required on the first save.</summary>
    public Optional<string?> AppleKeyId { get; init; }

    /// <summary>Apple only: the Sign in with Apple key (the <c>.p8</c> file's text, a PEM P-256 private key, at most 4,096 characters). Required on the first save; never returned.</summary>
    public Optional<SecretValue?> ApplePrivateKey { get; init; }

    /// <summary>
    /// The extra audiences a native ID token may carry (spec 0025): Google's iOS and Android OAuth client IDs, or Apple's
    /// app bundle IDs. 0 to 10 distinct entries of 1 to 255 visible ASCII characters; a sent list replaces the saved one.
    /// </summary>
    public Optional<IReadOnlyList<string>?> NativeClientIds { get; init; }

    public bool IsEmpty() =>
        !Enabled.HasValue && !ClientId.HasValue && !ClientSecret.HasValue && !AppleTeamId.HasValue && !AppleKeyId.HasValue && !ApplePrivateKey.HasValue
        && !NativeClientIds.HasValue;
}

/// <summary>
/// One of the project's sign in providers. Its secret (Google's client secret, Apple's private key) is never returned;
/// <c>has_secret</c> says whether one is saved.
/// </summary>
/// <param name="Provider"><c>google</c> or <c>apple</c>.</param>
/// <param name="Configured">Whether settings are saved. Every setting is <see langword="null"/> when not.</param>
/// <param name="Enabled">Whether users can sign in with it; <see langword="false"/> when not configured.</param>
/// <param name="ClientId">The Google client ID or the Apple Services ID.</param>
/// <param name="AppleTeamId">Apple only: the team ID.</param>
/// <param name="AppleKeyId">Apple only: the key ID.</param>
/// <param name="NativeClientIds">The extra audiences a native ID token may carry: Google's iOS and Android client IDs, Apple's bundle IDs. Empty when none are saved or the provider is not configured.</param>
/// <param name="HasSecret">Whether a client secret (Google) or private key (Apple) is saved.</param>
/// <param name="CallbackUrl">The URL to register as the redirect URI (Google) or return URL (Apple) of your client.</param>
/// <param name="CreatedAt">When the settings were first saved.</param>
/// <param name="UpdatedAt">When they last changed.</param>
internal sealed record OAuthProviderBody(string Provider, bool Configured, bool Enabled, string? ClientId, string? AppleTeamId, string? AppleKeyId,
    IReadOnlyList<string> NativeClientIds, bool HasSecret, string CallbackUrl, DateTimeOffset? CreatedAt, DateTimeOffset? UpdatedAt)
{
    public static OAuthProviderBody From(string provider, OAuthProvider? row, string callbackUrl) => row is null
        ? new OAuthProviderBody(provider, false, false, null, null, null, [], false, callbackUrl, null, null)
        : new OAuthProviderBody(provider, true, row.Enabled, row.ClientId, row.AppleTeamId, row.AppleKeyId, row.NativeClientIds, true, callbackUrl,
            row.CreatedAt, row.UpdatedAt);
}

/// <summary>The settings a save asks for, checked as a whole. <c>Changed</c> names the fields that differ (a sent secret always counts).</summary>
internal sealed record OAuthProviderDraft(bool Enabled, string ClientId, SecretValue? NewSecret, string? AppleTeamId, string? AppleKeyId,
    IReadOnlyList<string> NativeClientIds, IReadOnlyList<string> Changed);

/// <summary>Where Google and Apple send the browser back: one fixed path per provider for the whole instance (spec 0022).</summary>
internal static class OAuthCallbackUrl
{
    /// <summary>The path of the callback, outside <c>/v1</c>.</summary>
    public const string Pattern = "/auth/oauth/{provider}/callback";

    /// <summary>
    /// <c>Auth:OAuth:CallbackBaseUrl</c>, else the request's scheme and host, plus the provider's callback path. A request
    /// that came to the console's own host (spec 0105) gets the API address: the callback answers only there.
    /// </summary>
    public static string For(AuthOptions.OAuthSettings settings, HttpRequest request, string provider)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(request);
        var services = request.HttpContext.RequestServices;
        var origin = settings.CallbackBase
            ?? (services.GetRequiredService<ConsoleHost>().Of(request.HttpContext) is HostKind.Console
                ? services.GetRequiredService<PublicUrl>().Origin
                : OriginRules.Of(request.Scheme, request.Host.Value ?? "localhost"));
        return $"{origin}/auth/oauth/{provider}/callback";
    }
}

/// <summary>The checks of a provider save (spec 0022, AC-1 and AC-2).</summary>
internal static partial class OAuthProviderRules
{
    public const int MaxClientIdLength = 255;

    public const int MaxClientSecretLength = 512;

    public const int MaxPrivateKeyLength = 4096;

    /// <summary>Spec 0025, AC-4: the most native client IDs a provider keeps.</summary>
    public const int MaxNativeClientIds = 10;

    /// <summary>The <c>400</c> field error for an unknown provider in the path.</summary>
    public static FieldError UnknownProvider(string? text) =>
        new("path", "provider", "invalid_value", $"The provider must be google or apple, not '{Shorten(text)}'.");

    /// <summary>
    /// Applies <paramref name="request"/> to <paramref name="current"/> (or to nothing on the first save) and checks the
    /// result as a whole. Returns the draft, or adds one error per bad field.
    /// </summary>
    public static OAuthProviderDraft? Apply(string provider, OAuthProvider? current, UpdateOAuthProviderRequest request, List<FieldError> errors)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(errors);
        if (request.IsEmpty())
        {
            errors.Add(new FieldError("body", "body", "required", "Send at least one field."));
            return null;
        }

        var apple = provider == OAuthProviderNames.Apple;
        var changed = new List<string>();
        if (apple && request.ClientSecret.HasValue)
        {
            errors.Add(NotAllowed("client_secret", "Apple takes a private key, not a client secret: send apple_private_key."));
        }

        if (!apple)
        {
            foreach (var (name, sent) in new[] { ("apple_team_id", request.AppleTeamId.HasValue), ("apple_key_id", request.AppleKeyId.HasValue), ("apple_private_key", request.ApplePrivateKey.HasValue) })
            {
                if (sent)
                {
                    errors.Add(NotAllowed(name, "Only the apple provider takes this field."));
                }
            }
        }

        var enabled = current?.Enabled ?? true;
        if (request.Enabled.HasValue)
        {
            if (request.Enabled.Value is not { } value)
            {
                errors.Add(Required("enabled", "Send true or false; leave the field out to keep it."));
            }
            else
            {
                enabled = value;
            }
        }

        var clientId = current?.ClientId;
        if (request.ClientId.HasValue)
        {
            var value = request.ClientId.Value;
            if (value is null)
            {
                errors.Add(Required("client_id", "A provider needs its client ID; leave the field out to keep it."));
            }
            else if (value.Length is 0 or > MaxClientIdLength || value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            {
                errors.Add(Invalid("client_id", $"A client ID is 1 to {MaxClientIdLength} visible characters with no spaces."));
            }
            else
            {
                clientId = value;
            }
        }
        else if (current is null)
        {
            errors.Add(Required("client_id", "The first save needs client_id."));
        }

        SecretValue? secret = null;
        var secretField = apple ? "apple_private_key" : "client_secret";
        var sentSecret = apple ? request.ApplePrivateKey : request.ClientSecret;
        if (sentSecret.HasValue)
        {
            var value = sentSecret.Value;
            if (value is null)
            {
                errors.Add(Required(secretField, "A provider needs its secret; leave the field out to keep the saved one."));
            }
            else if (apple)
            {
                var pem = value.Reveal();
                if (pem.Length > MaxPrivateKeyLength || !AppleClientSecret.IsP256PrivateKey(pem))
                {
                    errors.Add(Invalid(secretField, $"Send the Sign in with Apple key: the .p8 file's text, a PEM P-256 private key of at most {MaxPrivateKeyLength} characters."));
                }
                else
                {
                    secret = value;
                }
            }
            else if (value.Reveal().Length is 0 or > MaxClientSecretLength)
            {
                errors.Add(Invalid(secretField, $"A client secret is 1 to {MaxClientSecretLength} characters."));
            }
            else
            {
                secret = value;
            }
        }
        else if (current is null)
        {
            errors.Add(Required(secretField, $"The first save needs {secretField}."));
        }

        var teamId = current?.AppleTeamId;
        var keyId = current?.AppleKeyId;
        if (apple)
        {
            teamId = AppleId("apple_team_id", request.AppleTeamId, teamId, current is null, errors);
            keyId = AppleId("apple_key_id", request.AppleKeyId, keyId, current is null, errors);
        }

        var nativeClientIds = current?.NativeClientIds ?? [];
        if (request.NativeClientIds.HasValue)
        {
            nativeClientIds = NativeIds(request.NativeClientIds.Value, nativeClientIds, errors);
        }

        if (errors.Count > 0)
        {
            return null;
        }

        if (current is null || enabled != current.Enabled)
        {
            changed.Add("enabled");
        }

        if (current is null || clientId != current.ClientId)
        {
            changed.Add("client_id");
        }

        if (secret is not null)
        {
            changed.Add(secretField);
        }

        if (apple && (current is null || teamId != current.AppleTeamId))
        {
            changed.Add("apple_team_id");
        }

        if (apple && (current is null || keyId != current.AppleKeyId))
        {
            changed.Add("apple_key_id");
        }

        if (current is not null && !nativeClientIds.SequenceEqual(current.NativeClientIds, StringComparer.Ordinal))
        {
            changed.Add("native_client_ids");
        }

        return new OAuthProviderDraft(enabled, clientId!, secret, teamId, keyId, nativeClientIds, changed);
    }

    // Spec 0025, AC-4: 0 to 10 distinct entries (ordinal) of 1 to 255 characters from \x21 to \x7E each.
    private static IReadOnlyList<string> NativeIds(IReadOnlyList<string>? sent, IReadOnlyList<string> current, List<FieldError> errors)
    {
        const string Field = "native_client_ids";
        if (sent is null)
        {
            errors.Add(Required(Field, "Send a list, [] for none; leave the field out to keep the saved one."));
            return current;
        }

        if (sent.Count > MaxNativeClientIds)
        {
            errors.Add(Invalid(Field, $"Send at most {MaxNativeClientIds} native client IDs."));
            return current;
        }

        if (sent.Any(id => id is null || id.Length is 0 or > MaxClientIdLength || id.Any(c => c is < '\x21' or > '\x7E')))
        {
            errors.Add(Invalid(Field, $"Each native client ID is 1 to {MaxClientIdLength} visible ASCII characters with no spaces."));
            return current;
        }

        if (sent.Distinct(StringComparer.Ordinal).Count() != sent.Count)
        {
            errors.Add(new FieldError("body", Field, "invalid_value", "Each native client ID may appear once."));
            return current;
        }

        return [.. sent];
    }

    private static string? AppleId(string field, Optional<string?> sent, string? current, bool first, List<FieldError> errors)
    {
        if (!sent.HasValue)
        {
            if (first)
            {
                errors.Add(Required(field, $"The first save needs {field}."));
            }

            return current;
        }

        if (sent.Value is null)
        {
            errors.Add(Required(field, "Apple needs this field; leave it out to keep it."));
            return current;
        }

        if (!AppleIdFormat().IsMatch(sent.Value))
        {
            errors.Add(Invalid(field, "It is 10 capital letters or digits, as shown in your Apple developer account."));
            return current;
        }

        return sent.Value;
    }

    private static FieldError Required(string field, string reason) => new("body", field, "required", reason);

    private static FieldError Invalid(string field, string reason) => new("body", field, "invalid_format", reason);

    private static FieldError NotAllowed(string field, string reason) => new("body", field, "not_allowed", reason);

    private static string Shorten(string? text) =>
        text is null ? "" : new string([.. text.Take(32).Where(c => !char.IsControl(c))]);

    [GeneratedRegex("^[A-Z0-9]{10}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex AppleIdFormat();
}
