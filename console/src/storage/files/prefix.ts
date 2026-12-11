/** The largest prefix the server takes, in UTF-8 bytes (spec 0041). */
export const maxPrefixBytes = 1024;

const encoder = new TextEncoder();

/** UTF-8 length of a text. */
export function byteLength(text: string) {
  return encoder.encode(text).length;
}

/**
 * A well formed folder (spec 0052, AC-9): empty, or one or more segments each followed by `/`, with no empty, `.` or
 * `..` segment, no control character or `\`, at most 1,024 bytes. Anything else is dropped from the address.
 */
export function isFolder(prefix: string): boolean {
  if (prefix === "") {
    return true;
  }
  if (!prefix.endsWith("/") || byteLength(prefix) > maxPrefixBytes) {
    return false;
  }
  if (/[\u0000-\u001f\u007f\\]/.test(prefix)) {
    return false;
  }
  return prefix
    .slice(0, -1)
    .split("/")
    .every((segment) => segment !== "" && segment !== "." && segment !== "..");
}

/** The breadcrumb's folders: `a/b/` gives `[{ name: "a", path: "a/" }, { name: "b", path: "a/b/" }]`. */
export function foldersOf(prefix: string): { name: string; path: string }[] {
  const parts = prefix.split("/").filter((p) => p !== "");
  return parts.map((name, i) => ({
    name,
    path: parts.slice(0, i + 1).join("/") + "/",
  }));
}
