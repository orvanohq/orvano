using System.Reflection;
using Orvano.Wire.Versions;

namespace Orvano.Infrastructure.Versions;

/// <summary>
/// The running Orvano's version: the entry assembly's informational version without build metadata (spec 0092,
/// AC-15; spec 0095). Backups record it, restores and the upgrade compare it, and the update check reports it.
/// </summary>
public static class OrvanoVersion
{
    /// <summary>The version text, such as <c>0.4.0</c> or <c>0.3.0-dev</c>.</summary>
    public static string Current { get; } = Read();

    /// <summary>The parsed version, or <see langword="null"/> when the build carries no SemVer version.</summary>
    public static ReleaseVersion? Parsed { get; } = ReleaseVersion.TryParse(Current);

    private static string Read()
    {
        var version = (Assembly.GetEntryAssembly() ?? typeof(OrvanoVersion).Assembly).GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        var plus = version.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 ? version : version[..plus];
    }
}
