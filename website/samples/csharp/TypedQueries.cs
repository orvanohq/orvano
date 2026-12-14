using Orvano.Types;

namespace Orvano.Sdk.Samples;

// Reads and writes the posts table through the generated OrvanoTypes.cs (`orvano types --lang cs`): typed filters,
// an expanded relation, an insert that sends only what you set, and an update that clears a column.
internal static class TypedQueries
{
    public static async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        using var orvano = Connect.FromEnvironment();
        if (orvano is null)
        {
            return 1;
        }

        var posts = Tables.Posts;

        // Each filter takes only its column's type: Views.Gte takes a long, Status.In the PostStatus values.
        var page = await orvano.Db.Table(posts)
            .Where(posts.Status.In(PostStatus.Published, PostStatus.InReview))
            .Where(posts.Views.Gte(100))
            .OrderByDescending(posts.CreatedAt)
            .Expand(posts.Author)
            .Limit(20)
            .PageAsync(cancellationToken);

        foreach (var post in page.Data)
        {
            Console.WriteLine($"{post.Title} by {post.Author?.Name ?? "nobody"} ({post.Views} views)");
        }

        // Title is required, so the compiler asks for it; status and views take the table's defaults.
        var made = await orvano.Db.Table(posts).InsertAsync(new PostInsert { Title = "Hello", Body = "First post" }, cancellationToken: cancellationToken);

        // Only the properties you assign are sent: this sets status and clears body.
        await orvano.Db.Table(posts).UpdateAsync(made.Id, new PostUpdate { Status = PostStatus.Published, Body = null }, cancellationToken: cancellationToken);

        // The untyped builder works on any table by name, with JsonObject rows.
        var count = await orvano.Db.From("posts").Eq("status", "draft").CountAsync(cancellationToken);
        Console.WriteLine($"{count} drafts");
        return 0;
    }
}
