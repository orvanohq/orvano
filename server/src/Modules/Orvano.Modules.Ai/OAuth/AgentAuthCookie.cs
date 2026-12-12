using Microsoft.AspNetCore.Http;

namespace Orvano.Modules.Ai.OAuth;

/// <summary>
/// The cookie that binds a sign in request to the browser that started it (spec 0063, AC-9): the handle lives only
/// here, HttpOnly, never in a URL, a page or a script.
/// </summary>
internal static class AgentAuthCookie
{
    public const string Name = "__Host-orvano_agent_auth";

    public static void Set(HttpResponse response, string handle, TimeSpan lifetime) =>
        response.Cookies.Append(Name, handle, Options(lifetime));

    public static void Clear(HttpResponse response) => response.Cookies.Delete(Name, Options(null));

    /// <summary>The stored hash of the cookie's handle, or <see langword="null"/> with no cookie or one of the wrong form (no lookup then).</summary>
    public static byte[]? HashOf(HttpRequest request) =>
        request.Cookies.TryGetValue(Name, out var value) ? OAuthSecrets.HashOf(value) : null;

    private static CookieOptions Options(TimeSpan? lifetime) => new()
    {
        Path = "/",
        Secure = true,
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        MaxAge = lifetime,
        IsEssential = true,
    };
}
