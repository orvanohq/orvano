using System.Net;
using System.Text.Json;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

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

    /// <summary>A small Next.js source (spec 0082): <c>app/package.json</c> naming <c>next</c>, a config and a page, in one top folder.</summary>
    public static byte[] NextSource(string marker = "v1") => Zip(
        ("app/package.json", """{"name":"shop","scripts":{"build":"next build"},"dependencies":{"next":"16.0.0","react":"19.0.0","react-dom":"19.0.0"}}"""),
        ("app/next.config.mjs", "export default { output: 'standalone' };"),
        ("app/app/page.js", $"export default function Page() {{ return <p>{marker}</p>; }}"));

    /// <summary>Creates a <c>nextjs</c> site and answers its body.</summary>
    public static Task<JsonElement> CreateNextSiteAsync(this HttpClient client, TestSession session, string project, string name = "shop") =>
        client.CreateSiteAsync(session, project, name, new { name, framework = "nextjs" });

    /// <summary>Reads a deployment through the API.</summary>
    public static async Task<JsonElement> SiteDeploymentAsync(this HttpClient client, TestSession session, string project, string deployment, string site = "shop") =>
        await JsonAsync(await client.SendAsync(Sites(HttpMethod.Get, $"/{site}/deployments/{deployment}", session, project), Cancel), HttpStatusCode.OK, Cancel);

    /// <summary>Reads a deployment's build log through the API.</summary>
    public static async Task<JsonElement> SiteLogsAsync(this HttpClient client, TestSession session, string project, string deployment, string query = "",
        string site = "shop") =>
        await JsonAsync(await client.SendAsync(Sites(HttpMethod.Get, $"/{site}/deployments/{deployment}/logs{query}", session, project), Cancel), HttpStatusCode.OK, Cancel);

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

    /// <summary>Promotes a deployment and answers the site.</summary>
    public static async Task<JsonElement> PromoteAsync(this HttpClient client, TestSession session, string project, string deployment, string site = "blog") =>
        await JsonAsync(await client.SendAsync(Sites(HttpMethod.Post, $"/{site}/deployments/{deployment}/promote", session, project), Cancel), HttpStatusCode.OK, Cancel);

    /// <summary>Rolls a site back and answers it.</summary>
    public static async Task<JsonElement> RollbackAsync(this HttpClient client, TestSession session, string project, string site = "blog") =>
        await JsonAsync(await client.SendAsync(Sites(HttpMethod.Post, $"/{site}/rollback", session, project), Cancel), HttpStatusCode.OK, Cancel);

    /// <summary>A GET on a site address, answering its status and body text.</summary>
    public static async Task<(HttpStatusCode Status, string Body)> SiteTextAsync(this HttpClient client, string label, string path = "/")
    {
        using var response = await client.SiteGetAsync(label, path);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Cancel));
    }

    /// <summary>An env map for a request body, its keys kept as written (an anonymous type's would be snake cased).</summary>
    public static Dictionary<string, string> Env(params (string Name, string Value)[] vars) => vars.ToDictionary(v => v.Name, v => v.Value, StringComparer.Ordinal);

    /// <summary>The site events of a project as <c>type</c>, in order.</summary>
    public static Task<List<string>> SiteOutboxAsync(string owner, string project) =>
        ColumnAsync(owner, "SELECT type FROM core.outbox_events WHERE project_id = $1 AND type LIKE 'site%' ORDER BY seq", Cancel, ProjectId.Parse(project, null).Value);

    /// <summary>The site audit rows of a project as <c>action target_type</c>, ordered by time then action.</summary>
    public static Task<List<string>> SiteAuditAsync(string owner, string project) =>
        ColumnAsync(owner, "SELECT action || ' ' || target_type FROM core.audit_events WHERE project_id = $1 AND action LIKE 'site%' ORDER BY occurred_at, action",
            Cancel, ProjectId.Parse(project, null).Value);

    /// <summary>The payloads of a project's events of one type, in order.</summary>
    public static async Task<List<JsonElement>> SitePayloadsAsync(string owner, string project, string type) =>
        [.. (await ColumnAsync(owner, "SELECT payload::text FROM core.outbox_events WHERE project_id = $1 AND type = $2 ORDER BY seq",
            Cancel, ProjectId.Parse(project, null).Value, type)).Select(text => JsonDocument.Parse(text).RootElement.Clone())];
}
