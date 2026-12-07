namespace Orvano.Modules.Projects.Cors;

/// <summary>
/// The app scheme rule of spec 0025 (AC-6): an <c>ios</c> or <c>android</c> identifier, lowercased, is an app scheme
/// only when it is a URI scheme, <c>^[a-z][a-z0-9+.-]*$</c>. An Android package with <c>_</c> never is.
/// </summary>
internal static class AppScheme
{
    /// <summary>Whether <paramref name="lowercase"/> (already lowercased) is a URI scheme.</summary>
    public static bool IsValid(string lowercase) =>
        lowercase.Length > 0
        && lowercase[0] is >= 'a' and <= 'z'
        && lowercase.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '+' or '.' or '-');
}
