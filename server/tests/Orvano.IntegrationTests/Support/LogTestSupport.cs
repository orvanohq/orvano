using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Logs.Writing;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Helpers for the tenant log tests (spec 0065).</summary>
internal static class LogTestSupport
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Writes everything the host's log buffer holds now (the background writer may also be flushing).</summary>
    public static async Task<int> FlushLogsAsync(this OrvanoAppFactory host)
    {
        var buffer = host.Services.GetRequiredService<TenantLogBuffer>();
        buffer.OfferNotices();
        return await host.Services.GetRequiredService<TenantLogWriter>().FlushNowAsync(Cancel);
    }

    /// <summary>The host's owner login on a port nothing listens on, for partitions that cannot be made.</summary>
    public static OwnerDataSource UnreachableOwner(IServiceProvider services) =>
        new(services.GetRequiredService<DatabaseLogins>(), 1, services.GetRequiredService<ILoggerFactory>(), connection => connection.Port = 1);

    /// <summary>A <c>GET /v1/logs</c> request as a console session in a project.</summary>
    public static HttpRequestMessage Logs(TestSession session, string project, string query = "") =>
        InProject(HttpMethod.Get, "/v1/logs" + (query.Length > 0 ? "?" + query : ""), session, project);

    /// <summary>Searches the project's logs and answers the page's entries.</summary>
    public static async Task<List<JsonElement>> SearchLogsAsync(this HttpClient client, TestSession session, string project, string query = "")
    {
        var page = await JsonAsync(await client.SendAsync(Logs(session, project, query), Cancel), HttpStatusCode.OK, Cancel);
        return [.. page.GetProperty("data").EnumerateArray()];
    }

    /// <summary>A member's string property, or null when it is JSON null.</summary>
    public static string? Text(this JsonElement element, string name) =>
        element.GetProperty(name).ValueKind == JsonValueKind.Null ? null : element.GetProperty(name).GetString();
}
