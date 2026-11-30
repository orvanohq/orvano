namespace Orvano.Wire.Paging;

/// <summary>One page of a list: <c>{ "data": [...], "next_cursor": "..." }</c>.</summary>
/// <typeparam name="T">The item type.</typeparam>
/// <param name="Data">The items on this page, in the list's fixed order.</param>
/// <param name="NextCursor">Send it as <c>cursor</c> to get the next page. Null on the last page.</param>
public sealed record Page<T>(IReadOnlyList<T> Data, string? NextCursor);
