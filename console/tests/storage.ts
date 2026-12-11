import type { Bucket, StorageEntry, StoredFile } from "@orvano/management";

import { page, sampleProject, type ApiMock } from "./fixtures";
import { projectPath } from "./helpers";

/** A bucket of `sampleProject` (spec 0052): 50 MiB, any type, private, nobody in its rules. */
export function bucket(name = "photos", extra: Partial<Bucket> = {}): Bucket {
  return {
    id: `bkt_01jf8k2m4q00000000000000${name.slice(0, 2).padEnd(2, "0")}`,
    name,
    max_file_size: 50 * 1024 * 1024,
    allowed_mime_types: [],
    public: false,
    rules: { read: [], create: [], update: [], delete: [] },
    created_at: "2026-12-01T10:00:00.000000Z",
    updated_at: "2026-12-02T10:00:00.000000Z",
    ...extra,
  } as Bucket;
}

let counter = 0;

/** A file of `photos` named `name`. */
export function storedFile(
  name: string,
  extra: Partial<StoredFile> = {},
): StoredFile {
  counter += 1;
  return {
    id: `fil_01jf8k2m4q${counter.toString().padStart(16, "0")}`,
    bucket: "photos",
    bucket_id: bucket().id,
    name,
    size: 2048,
    mime_type: "image/png",
    sha256: "a".repeat(64),
    owner_id: null,
    metadata: {},
    created_at: "2026-12-03T10:00:00.000000Z",
    updated_at: "2026-12-03T11:00:00.000000Z",
    ...extra,
  } as StoredFile;
}

/** The text of `prefix` up to and including its last `/`. */
const levelOf = (prefix: string) =>
  prefix.slice(0, prefix.lastIndexOf("/") + 1);

/** A folder entry for `path` (ending in `/`) seen from `prefix`. */
export function folder(path: string, prefix = ""): StorageEntry {
  return {
    kind: "folder",
    name: path.slice(levelOf(prefix).length, -1),
    path,
    file: null,
    thumbnail_url: null,
    thumbnail_expires_at: null,
  };
}

/** A file entry, with a thumbnail link when `thumbnail` is set. */
export function fileEntry(
  file: StoredFile,
  prefix = "",
  thumbnail: { url: string; expires_at: string } | null = null,
): StorageEntry {
  return {
    kind: "file",
    name: file.name.slice(levelOf(prefix).length),
    path: file.name,
    file,
    thumbnail_url: thumbnail?.url ?? null,
    thumbnail_expires_at: thumbnail?.expires_at ?? null,
  };
}

/** The Storage landing, or a bucket tab's address. */
export const storagePath = (
  tab: "" | "rules/" | "settings/" = "",
  query = "",
) => `${projectPath(`/project/storage/${tab}`)}${query}`;

/** A bucket's Files tab, optionally in a folder. */
export const filesPath = (name = "photos", prefix = "", extra = "") =>
  storagePath(
    "",
    `&bucket=${name}${prefix ? `&prefix=${encodeURIComponent(prefix)}` : ""}${extra}`,
  );

export const browseKey = (name = "photos") =>
  `GET /v1/storage/buckets/${name}/browse`;

/** The browse query the Files tab sends for a folder and filter, as the browser encodes it. */
export function browseQuery(prefix = "", cursor?: string) {
  const params = new URLSearchParams();
  if (prefix) {
    params.set("prefix", prefix);
  }
  params.set("thumbnail", "320");
  params.set("limit", "100");
  if (cursor) {
    params.set("cursor", cursor);
  }
  return `?${params.toString()}`;
}

/** One bucket in the list and its `bucket.get`, and a browse answer for its top level. */
export function answerBucket(
  api: ApiMock,
  value: Bucket = bucket(),
  entries: StorageEntry[] = [],
) {
  api.set("GET /v1/storage/buckets", { status: 200, body: page([value]) });
  api.set(`GET /v1/storage/buckets/${value.name}`, {
    status: 200,
    body: value,
  });
  api.set(browseKey(value.name), { status: 200, body: page(entries) });
}

export { page, sampleProject };
