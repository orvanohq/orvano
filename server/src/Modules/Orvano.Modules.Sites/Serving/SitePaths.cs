using Microsoft.AspNetCore.StaticFiles;
using Orvano.Wire.Sandbox;

namespace Orvano.Modules.Sites.Serving;

/// <summary>What a request path maps to in a deployment (spec 0076, AC-10).</summary>
internal abstract record PathAnswer
{
    /// <summary>Serve a file of the deployment with this status (200, or 404 for <c>404.html</c>).</summary>
    public sealed record File(string Path, ManifestFile Entry, int Status) : PathAnswer;

    /// <summary>A <c>308</c> to the folder's own path with a slash (decoded; the server encodes it and adds the query).</summary>
    public sealed record Redirect(string Location) : PathAnswer;

    /// <summary>The plain text <c>404</c>.</summary>
    public sealed record NotFound : PathAnswer;
}

/// <summary>
/// The path rules of spec 0076 (AC-10), pure: <c>/</c> or a trailing slash serves that folder's <c>index.html</c>; then the
/// exact file; then, when <c>&lt;path&gt;/index.html</c> exists, a <c>308</c> to <c>&lt;path&gt;/</c>; then
/// <c>&lt;path&gt;.html</c>; a miss whose last segment has no <c>.</c> serves the fallback; any other miss serves the root
/// <c>404.html</c> with <c>404</c>, else the plain <c>404</c>. Paths compare ordinally, as sent, with no normalization.
/// </summary>
internal static class SitePaths
{
    private static readonly FileExtensionContentTypeProvider Types = BuildTypes();

    public static PathAnswer Resolve(string requestPath, IReadOnlyDictionary<string, ManifestFile> files, string? fallback)
    {
        if (!requestPath.StartsWith('/'))
        {
            return Miss(files);
        }

        var rel = requestPath[1..];
        var folder = rel.Length == 0 || rel.EndsWith('/');
        var bare = folder ? rel.TrimEnd('/') : rel;
        // An empty segment anywhere (//, /docs//) is a path SourcePaths refuses, the root's own // included.
        if ((bare.Length > 0 && (SourcePaths.Clean(bare) != bare || (folder && rel.Length - bare.Length != 1))) || (bare.Length == 0 && rel.Length > 0))
        {
            return Miss(files);
        }

        if (folder)
        {
            var index = bare.Length == 0 ? "index.html" : bare + "/index.html";
            if (files.TryGetValue(index, out var indexFile))
            {
                return new PathAnswer.File(index, indexFile, 200);
            }
        }
        else
        {
            if (files.TryGetValue(bare, out var exact))
            {
                return new PathAnswer.File(bare, exact, 200);
            }

            if (files.ContainsKey(bare + "/index.html"))
            {
                return new PathAnswer.Redirect(requestPath + "/");
            }

            if (files.TryGetValue(bare + ".html", out var html))
            {
                return new PathAnswer.File(bare + ".html", html, 200);
            }
        }

        var last = bare.Length == 0 ? "" : bare[(bare.LastIndexOf('/') + 1)..];
        if (!last.Contains('.', StringComparison.Ordinal) && fallback is not null && files.TryGetValue(fallback, out var spa))
        {
            return new PathAnswer.File(fallback, spa, 200);
        }

        return Miss(files);
    }

    /// <summary>The content type of a path, from its extension; <c>; charset=utf-8</c> on text types.</summary>
    public static string ContentTypeOf(string path)
    {
        if (!Types.TryGetContentType(path, out var type))
        {
            return "application/octet-stream";
        }

        var textual = type.StartsWith("text/", StringComparison.Ordinal)
            || type is "application/javascript" or "application/json" or "application/xml" or "image/svg+xml" or "application/manifest+json"
                or "application/ld+json" or "application/xhtml+xml" or "application/rss+xml" or "application/atom+xml";
        return textual ? type + "; charset=utf-8" : type;
    }

    private static PathAnswer Miss(IReadOnlyDictionary<string, ManifestFile> files) =>
        files.TryGetValue("404.html", out var page) ? new PathAnswer.File("404.html", page, 404) : new PathAnswer.NotFound();

    private static FileExtensionContentTypeProvider BuildTypes()
    {
        var provider = new FileExtensionContentTypeProvider();
        provider.Mappings[".js"] = "text/javascript";
        provider.Mappings[".mjs"] = "text/javascript";
        provider.Mappings[".wasm"] = "application/wasm";
        provider.Mappings[".webmanifest"] = "application/manifest+json";
        provider.Mappings[".map"] = "application/json";
        provider.Mappings[".avif"] = "image/avif";
        provider.Mappings[".woff2"] = "font/woff2";
        provider.Mappings[".woff"] = "font/woff";
        return provider;
    }
}
