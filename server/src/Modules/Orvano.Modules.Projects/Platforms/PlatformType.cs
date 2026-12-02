namespace Orvano.Modules.Projects.Platforms;

/// <summary>What kind of client app a platform is (spec 0012). It never changes after the platform is made.</summary>
internal enum PlatformType
{
    /// <summary>A web app, identified by its exact origin.</summary>
    Web,

    /// <summary>An iOS app, identified by its bundle id.</summary>
    Ios,

    /// <summary>An Android app, identified by its package name.</summary>
    Android,
}

/// <summary>The wire names of <see cref="PlatformType"/>: <c>web</c>, <c>ios</c> and <c>android</c>.</summary>
internal static class PlatformTypes
{
    public const string Web = "web";
    public const string Ios = "ios";
    public const string Android = "android";

    public static string ToName(this PlatformType type) => type switch
    {
        PlatformType.Web => Web,
        PlatformType.Ios => Ios,
        PlatformType.Android => Android,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown platform type."),
    };

    /// <summary>Parses a wire name exactly.</summary>
    public static bool TryFromName(string? name, out PlatformType type)
    {
        (var found, type) = name switch
        {
            Web => (true, PlatformType.Web),
            Ios => (true, PlatformType.Ios),
            Android => (true, PlatformType.Android),
            _ => (false, PlatformType.Web),
        };
        return found;
    }

    public static PlatformType FromName(string name) =>
        TryFromName(name, out var type) ? type : throw new InvalidOperationException($"Unknown platform type '{name}'.");
}
