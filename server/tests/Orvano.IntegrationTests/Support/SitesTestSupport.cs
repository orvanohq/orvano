using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Helpers for the static sites tests (spec 0076).</summary>
internal static class SitesTestSupport
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>A sites request (<c>/v1/sites...</c>) as a console session in a project.</summary>
    public static HttpRequestMessage Sites(HttpMethod method, string path, TestSession session, string project, object? json = null, HttpContent? content = null)
    {
        var request = InProject(method, "/v1/sites" + path, session, project, json);
        if (content is not null)
        {
            request.Content = content;
        }

        return request;
    }

    /// <summary>Creates a site and answers its body.</summary>
    public static async Task<JsonElement> CreateSiteAsync(this HttpClient client, TestSession session, string project, string name = "blog", object? body = null) =>
        await JsonAsync(await client.SendAsync(Sites(HttpMethod.Post, "", session, project, body ?? new { name }), Cancel), HttpStatusCode.Created, Cancel);

    /// <summary>The multipart body of a deployment upload: one part named <paramref name="part"/>.</summary>
    public static MultipartFormDataContent ArchiveForm(byte[] archive, string part = "archive") => SourceForm(archive, part, "site.zip");

    /// <summary>Uploads a deployment and answers its response.</summary>
    public static Task<HttpResponseMessage> UploadAsync(this HttpClient client, TestSession session, string project, byte[] archive, string site = "blog",
        string query = "") =>
        client.SendAsync(Sites(HttpMethod.Post, $"/{site}/deployments{query}", session, project, content: ArchiveForm(archive)), Cancel);

    /// <summary>Uploads a deployment and answers its body.</summary>
    public static async Task<JsonElement> DeployAsync(this HttpClient client, TestSession session, string project, byte[] archive, string site = "blog",
        string query = "") =>
        await JsonAsync(await client.UploadAsync(session, project, archive, site, query), HttpStatusCode.Created, Cancel);

    /// <summary>A plain request to a site address, such as <c>docs</c> or <c>&lt;id&gt;--docs</c>.</summary>
    public static HttpRequestMessage OnSite(HttpMethod method, string label, string path = "/") =>
        new(method, $"http://{label}.sites.test.localhost{path}");

    /// <summary>A GET on a site address.</summary>
    public static Task<HttpResponseMessage> SiteGetAsync(this HttpClient client, string label, string path = "/") =>
        client.SendAsync(OnSite(HttpMethod.Get, label, path), Cancel);

    /// <summary>The preview label of a deployment ID (<c>sdp_...</c>) on a site.</summary>
    public static string PreviewLabel(string deploymentId, string site = "blog") => deploymentId["sdp_".Length..] + "--" + site;

    /// <summary>A small SPA: <c>dist/index.html</c>, <c>dist/app.js</c> and <c>dist/about/index.html</c> in one top folder.</summary>
    public static byte[] SpaArchive(string marker = "v1") => Zip(
        ("dist/index.html", $"<html>{marker}</html>"),
        ("dist/app.js", "console.log('app');"),
        ("dist/about/index.html", "<p>about</p>"));

    /// <summary>The site files on disk of a host.</summary>
    public static string[] SiteFilesOnDisk(this OrvanoAppFactory host) =>
        Directory.Exists(Path.Combine(host.SitesRoot, "projects"))
            ? Directory.GetFiles(Path.Combine(host.SitesRoot, "projects"), "*", SearchOption.AllDirectories)
            : [];
}
