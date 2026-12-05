/** One page of a cursor list. `next_cursor` is `null` on the last page. */
export type Page<T> = { data: T[]; next_cursor: string | null };

/**
 * Walks every page: calls `fetchPage(undefined)`, yields each item of `data` in order, then calls again with
 * `next_cursor` until it is `null`. An error from any page reaches the caller.
 */
export async function* walkPages<T>(
  fetchPage: (cursor: string | undefined) => Promise<Page<T>>,
): AsyncGenerator<T> {
  let cursor: string | undefined = undefined;
  do {
    const page: Page<T> = await fetchPage(cursor);
    yield* page.data;
    cursor = page.next_cursor ?? undefined;
  } while (cursor !== undefined);
}
