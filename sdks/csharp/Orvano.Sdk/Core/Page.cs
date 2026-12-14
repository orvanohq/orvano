using System.Runtime.CompilerServices;

namespace Orvano.Sdk;

/// <summary>One page of a cursor list. <see cref="NextCursor"/> is null on the last page.</summary>
/// <typeparam name="T">The item type.</typeparam>
/// <param name="Data">The items of this page, in order.</param>
/// <param name="NextCursor">The cursor of the next page, or null on the last page.</param>
public sealed record Page<T>(IReadOnlyList<T> Data, string? NextCursor);

/// <summary>Walks cursor lists for the generated <c>...AllAsync</c> methods.</summary>
internal static class Pages
{
    /// <summary>
    /// Calls <paramref name="fetch"/> with <paramref name="start"/>, yields each item in order, then calls again with
    /// the page's next cursor until it is null.
    /// </summary>
    public static async IAsyncEnumerable<T> WalkAsync<T>(
        Func<string?, CancellationToken, Task<Page<T>>> fetch,
        string? start,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var cursor = start;
        do
        {
            var page = await fetch(cursor, cancellationToken).ConfigureAwait(false);
            foreach (var item in page.Data)
            {
                yield return item;
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);
    }
}
