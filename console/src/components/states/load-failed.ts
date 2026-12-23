/** What `loadFailed` needs of a list's query. */
type ListQuery = { isError: boolean; data: unknown };

/** Whether what was read holds no rows: a page (`data` or `items`), an infinite query's pages or a plain array. */
function isEmpty(data: unknown): boolean {
  if (data === undefined || data === null) {
    return true;
  }
  if (Array.isArray(data)) {
    return data.length === 0;
  }
  if (typeof data !== "object") {
    return false;
  }
  if ("pages" in data && Array.isArray(data.pages)) {
    return data.pages.every(isEmpty);
  }
  const rows =
    "data" in data ? data.data : "items" in data ? data.items : undefined;
  return Array.isArray(rows) && rows.length === 0;
}

/**
 * Whether a list shows its failure in place of its rows (spec 0098, AC-10): nothing was read yet, or a refresh failed
 * over an empty list, which would otherwise still say there is nothing. Rows that did load stay, and `LoadMore` shows
 * the failure under them.
 */
export const loadFailed = (query: ListQuery): boolean =>
  query.isError && isEmpty(query.data);
