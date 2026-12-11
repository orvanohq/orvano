using System.Net;
using System.Text.Json;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.StorageTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Helpers for the file column tests (spec 0051).</summary>
public static class FileColumnTestSupport
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>A private bucket: read, update and delete <c>owner</c>, create <c>users</c>.</summary>
    public static readonly object PrivateBucket = new
    {
        name = "private",
        rules = new { read = new[] { "owner" }, create = new[] { "users" }, update = new[] { "owner" }, delete = new[] { "owner" } },
    };

    /// <summary>A public bucket any user may upload to.</summary>
    public static readonly object PublicBucket = new
    {
        name = "public",
        @public = true,
        rules = new { read = new[] { "users" }, create = new[] { "users" }, update = new[] { "owner" }, delete = new[] { "owner" } },
    };

    /// <summary>An <c>add_column</c> of type file.</summary>
    public static object FileColumn(string table, string column, string? bucket, string? onRowDelete = null, bool? required = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["type"] = "add_column",
            ["table"] = table,
            ["column"] = column,
            ["column_type"] = "file",
            ["bucket"] = bucket,
        };
        if (onRowDelete is not null)
        {
            body["on_row_delete"] = onRowDelete;
        }

        if (required is not null)
        {
            body["required"] = required;
        }

        return body;
    }

    /// <summary>
    /// A project with a server key (auth, database and storage scopes), the buckets <c>private</c> and <c>public</c>, and
    /// a table <c>posts</c> (read <c>users</c>, create <c>users</c>, update and delete <c>owner</c>) with a text column
    /// <c>title</c> and the file columns <c>photo</c> (bucket <c>private</c>, <c>on_row_delete: delete</c>) and
    /// <c>cover</c> (bucket <c>public</c>).
    /// </summary>
    public static async Task<(string Project, string Key)> FileProjectAsync(this HttpClient client, TestSession admin, string name = "Files")
    {
        var project = await client.CreateProjectIdAsync(admin, name, Cancel);
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel,
            [ApiScopes.AuthRead, ApiScopes.AuthWrite, ApiScopes.DatabaseRead, ApiScopes.DatabaseWrite, ApiScopes.StorageRead, ApiScopes.StorageWrite]);
        await client.CreateBucketAsync(admin, project, PrivateBucket);
        await client.CreateBucketAsync(admin, project, PublicBucket);
        await client.MigrateAsync(admin, project,
            CreateTable("posts"),
            AddColumn("posts", "title", "text"),
            FileColumn("posts", "photo", "private", "delete"),
            FileColumn("posts", "cover", "public"),
            SetRules("posts", read: ["users"], create: ["users"], update: ["owner"], delete: ["owner"]));
        return (project, key);
    }

    /// <summary>Uploads a PNG as the bearer (a user token or a key) and answers its <c>fil_</c> ID.</summary>
    public static async Task<string> UploadIdAsync(this HttpClient client, string? bearer, string project, string bucket, string name = "a.png") =>
        (await JsonAsync(await client.SendAsync(Files(HttpMethod.Post, $"{bucket}/files", bearer, project, content: Form(Png, name)), Cancel), HttpStatusCode.Created, Cancel))
        .GetProperty("id").GetString()!;

    /// <summary>A file column's link object of a row.</summary>
    public static (string Id, string? Url, string? ExpiresAt) LinkOf(JsonElement row, string column)
    {
        var link = row.GetProperty(column);
        Assert.Equal(JsonValueKind.Object, link.ValueKind);
        Assert.Equal(["expires_at", "id", "url"], link.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        return (link.GetProperty("id").GetString()!, link.GetProperty("url").GetString(), link.GetProperty("expires_at").GetString());
    }
}
