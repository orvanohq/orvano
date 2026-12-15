using Orvano.Wire.Functions;

namespace Orvano.Wire.Sites;

/// <summary>
/// One site framework (spec 0082, AC-1): how a site's uploads are treated. <c>static</c> serves the uploaded files;
/// <c>nextjs</c> builds the uploaded source on a runtime image and runs its standalone server.
/// </summary>
/// <param name="Name">The value of a site's <c>framework</c>.</param>
/// <param name="Runtime">The runtime image a build runs on, or null for a framework that is not built.</param>
/// <param name="BuildCommand">The build command in <c>/workspace</c>, or empty.</param>
/// <param name="StartCommand">The command a built image starts with, or empty.</param>
/// <param name="ExcludedPaths">What the CLI leaves out of an upload: folders end in <c>/</c>, <c>*</c> matches within a name.</param>
public sealed record SiteFramework(string Name, FunctionRuntime? Runtime, IReadOnlyList<string> BuildCommand, IReadOnlyList<string> StartCommand,
    IReadOnlyList<string> ExcludedPaths);

/// <summary>The site frameworks (spec 0082), shared by <c>orvano</c> and the CLI.</summary>
public static class SiteFrameworks
{
    /// <summary>The framework name of a static site.</summary>
    public const string StaticName = "static";

    /// <summary>The framework name of a Next.js site.</summary>
    public const string NextJsName = "nextjs";

    /// <summary>A static site: the upload's files are served as they are.</summary>
    public static SiteFramework Static { get; } = new(StaticName, null, [], [], []);

    /// <summary>A Next.js site: built with <c>build-nextjs</c> on the Node.js 22 image, run from its standalone output.</summary>
    public static SiteFramework NextJs { get; } = new(NextJsName, FunctionRuntimes.Node22, ["/opt/orvano/bin/build-nextjs"], ["/opt/orvano/bin/start-nextjs"],
        [".git/", ".orvano/", "node_modules/", ".next/", ".DS_Store", ".env*.local"]);

    /// <summary>Every framework.</summary>
    public static IReadOnlyList<SiteFramework> All { get; } = [Static, NextJs];

    /// <summary>The framework with this name, or null.</summary>
    public static SiteFramework? Find(string? name) => All.FirstOrDefault(f => f.Name == name);
}

/// <summary>The kinds and build states of a site deployment (spec 0082).</summary>
public static class SiteDeploymentStates
{
    /// <summary>Waiting for the build sandbox.</summary>
    public const string Queued = "queued";

    /// <summary>The build is running.</summary>
    public const string Building = "building";

    /// <summary>Served at its preview address; may be promoted.</summary>
    public const string Ready = "ready";

    /// <summary>The build failed; final.</summary>
    public const string Failed = "failed";

    /// <summary>Its image was removed by retention; final.</summary>
    public const string Expired = "expired";
}

/// <summary>The sources and the GitHub failure reasons of a site deployment (spec 0087, AC-16).</summary>
public static class SiteDeploymentSources
{
    /// <summary>Uploaded through <c>site_deployment.create</c>.</summary>
    public const string Upload = "upload";

    /// <summary>Deployed from a push or deploy now of a linked repository.</summary>
    public const string GitHub = "github";

    /// <summary>A deployment from GitHub whose download GitHub refused for good.</summary>
    public const string SourceUnavailable = "source_unavailable";

    /// <summary>A deployment from GitHub that met a deployment cap or the project's quota.</summary>
    public const string LimitReached = "limit_reached";

    /// <summary>The target of the link's production branch.</summary>
    public const string Production = "production";

    /// <summary>The target of every other branch.</summary>
    public const string Preview = "preview";
}
