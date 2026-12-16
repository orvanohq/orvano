namespace Orvano.Wire.Config;

/// <summary>
/// The parts of <c>orvano.json</c> a plan manages one by one (spec 0075, *File format*), in the format's order: the
/// order of the export, the plan's listing and the apply's creates.
/// </summary>
public static class ConfigSections
{
    /// <summary><c>auth.sign_in_methods</c>.</summary>
    public const string SignInMethods = "auth.sign_in_methods";

    /// <summary><c>auth.security</c>.</summary>
    public const string Security = "auth.security";

    /// <summary><c>auth.oauth_providers</c>.</summary>
    public const string OAuthProviders = "auth.oauth_providers";

    /// <summary><c>platforms</c>.</summary>
    public const string Platforms = "platforms";

    /// <summary><c>storage.buckets</c>.</summary>
    public const string Buckets = "storage.buckets";

    /// <summary><c>databases</c>: the project's databases besides <c>default</c> (spec 0094, AC-23).</summary>
    public const string Databases = "databases";

    /// <summary><c>database</c>: the migration files.</summary>
    public const string Database = "database";

    /// <summary><c>realtime.rooms</c>.</summary>
    public const string Rooms = "realtime.rooms";

    /// <summary><c>email.topics</c>.</summary>
    public const string Topics = "email.topics";

    /// <summary><c>email.templates</c>.</summary>
    public const string Templates = "email.templates";

    /// <summary><c>functions</c>, with their triggers.</summary>
    public const string Functions = "functions";

    /// <summary><c>secrets</c>: names only.</summary>
    public const string Secrets = "secrets";

    /// <summary><c>webhooks</c>.</summary>
    public const string Webhooks = "webhooks";

    /// <summary>Every part, in the format's order.</summary>
    public static IReadOnlyList<string> All { get; } =
        [SignInMethods, Security, OAuthProviders, Platforms, Buckets, Databases, Database, Rooms, Topics, Templates, Functions, Secrets, Webhooks];

    /// <summary>The part's place in <see cref="All"/>.</summary>
    public static int Rank(string section) => All.ToList().IndexOf(section) is var i and >= 0
        ? i
        : throw new ArgumentOutOfRangeException(nameof(section), section, "No such config section.");

    /// <summary>The part's path in the file, as names: <c>auth.security</c> is <c>["auth", "security"]</c>.</summary>
    public static IReadOnlyList<string> PathOf(string section) => section.Split('.');
}
