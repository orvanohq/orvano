/** Where the tab keeps each tus upload's address, so a reload can continue it (spec 0052, AC-17). */
export const resumeStorageKey = "orvano.console.uploads";

/** The longest `Storage:Uploads:MaxLifetime` allows; older entries are dropped when the store loads. */
const keepFor = 30 * 24 * 60 * 60 * 1000;

export type ResumeEntry = {
  project: string;
  bucket: string;
  name: string;
  size: number;
  last_modified: number;
  url: string;
  saved_at: number;
};

/** What identifies the same file dropped on the same destination again. */
export type ResumeKey = Pick<
  ResumeEntry,
  "project" | "bucket" | "name" | "size" | "last_modified"
>;

function same(a: ResumeKey, b: ResumeKey) {
  return (
    a.project === b.project &&
    a.bucket === b.bucket &&
    a.name === b.name &&
    a.size === b.size &&
    a.last_modified === b.last_modified
  );
}

function isEntry(value: unknown): value is ResumeEntry {
  if (typeof value !== "object" || value === null) {
    return false;
  }
  const e = value as Record<string, unknown>;
  return (
    typeof e.project === "string" &&
    typeof e.bucket === "string" &&
    typeof e.name === "string" &&
    typeof e.size === "number" &&
    typeof e.last_modified === "number" &&
    typeof e.url === "string" &&
    typeof e.saved_at === "number"
  );
}

function read(): ResumeEntry[] {
  try {
    const parsed: unknown = JSON.parse(
      window.sessionStorage.getItem(resumeStorageKey) ?? "[]",
    );
    return Array.isArray(parsed) ? parsed.filter(isEntry) : [];
  } catch {
    // No storage (a private mode that throws) or a value that is not ours: start empty.
    return [];
  }
}

function write(entries: ResumeEntry[]) {
  try {
    if (entries.length === 0) {
      window.sessionStorage.removeItem(resumeStorageKey);
    } else {
      window.sessionStorage.setItem(resumeStorageKey, JSON.stringify(entries));
    }
  } catch {
    // Storage full or refused: the upload still runs, it just cannot continue after a reload.
  }
}

/** The kept entries, without those older than 30 days (which are dropped from storage too). */
export function loadEntries(now = Date.now()): ResumeEntry[] {
  const all = read();
  const fresh = all.filter((e) => now - e.saved_at < keepFor);
  if (fresh.length !== all.length) {
    write(fresh);
  }
  return fresh;
}

export function findEntry(key: ResumeKey): ResumeEntry | undefined {
  return loadEntries().find((e) => same(e, key));
}

export function saveEntry(key: ResumeKey, url: string) {
  const others = loadEntries().filter((e) => !same(e, key));
  write([...others, { ...key, url, saved_at: Date.now() }]);
}

export function removeEntry(key: ResumeKey) {
  const all = loadEntries();
  const left = all.filter((e) => !same(e, key));
  if (left.length !== all.length) {
    write(left);
  }
}
