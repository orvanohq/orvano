// Lists one folder level of a bucket, the way the console's Files tab does: folders first in name order, then files,
// with a thumbnail link for each image. It runs in the browser on your Orvano console's own address, signed in as any
// member of the project, where the session cookie is sent. It reads only; browsing writes nothing.
const project = "prj_01jf8k2m4q0000000000000000";
const bucket = "photos";
const prefix = "albums/2026/";

type StoredFile = {
  id: string;
  name: string;
  size: number;
  mime_type: string;
  updated_at: string;
};

type StorageEntry = {
  kind: "folder" | "file";
  name: string;
  path: string;
  file: StoredFile | null;
  thumbnail_url: string | null;
  thumbnail_expires_at: string | null;
};

type StorageEntryPage = { data: StorageEntry[]; next_cursor: string | null };

type Problem = { code: string; detail: string; hint: string };

async function browse(cursor: string | null): Promise<StorageEntryPage> {
  // thumbnail asks for a 320 pixel WebP link per image; leave it out for no links.
  const query = new URLSearchParams({ prefix, limit: "100", thumbnail: "320" });
  if (cursor !== null) {
    query.set("cursor", cursor);
  }
  const response = await fetch(
    `/v1/storage/buckets/${encodeURIComponent(bucket)}/browse?${query}`,
    {
      credentials: "same-origin",
      headers: { Accept: "application/json", "Orvano-Project": project },
    },
  );
  if (!response.ok) {
    // storage.bucket_not_found (404), or pagination.cursor_invalid (400) for a cursor of another query.
    const problem = (await response.json()) as Problem;
    throw new Error(`${problem.code}: ${problem.detail} ${problem.hint}`);
  }
  return (await response.json()) as StorageEntryPage;
}

let cursor: string | null = null;
do {
  const page = await browse(cursor);
  for (const entry of page.data) {
    if (entry.kind === "folder") {
      // Browse entry.path as the next prefix to open the folder.
      console.log(`${entry.name}/`);
    } else if (entry.file !== null) {
      console.log(entry.name, entry.file.size, entry.thumbnail_url ?? "");
    }
  }
  cursor = page.next_cursor;
} while (cursor !== null);
