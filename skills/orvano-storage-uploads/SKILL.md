---
name: orvano-storage-uploads
description: Use when an app uploads, lists, downloads, links to or resizes files on Orvano, or a table row points at a file. Creates buckets with limits and rules, uploads in one request or resumably, signs expiring links, serves image transforms and wires file columns.
license: MIT
compatibility: Needs an Orvano server, CLI and SDKs from the same release. An installed copy names that release in metadata.orvano-version.
---

# Upload and serve files

A bucket is a named place for files, such as `avatars` or `invoices`, with a size limit per file, a list of accepted types, a public flag and four rules. A file is known by its `fil_` ID; its name may hold `/` to look like a folder but is not unique and never becomes a path on disk. Orvano reads each file's first bytes to decide its type, so a PDF sent as `image/png` is stored as `application/pdf`.

## When to use

- The app lets users upload avatars, photos, documents or video, or shows files back to them.
- You need a link to a file for an `<img>` tag, a download button or an email.
- You need thumbnails or other sizes of an image.
- A table row must point at a file (a recipe's photo, a user's avatar).

Use `orvano-permissions` to decide who may read, upload, change and delete a bucket's files, `orvano-schema-design` for the migration that adds a `file` column, and `orvano-realtime` to hear file events live on the storage channel of a bucket.

## Buckets

Create a bucket before the app uses it: `create_bucket` (MCP), the console, `orvano.json`, or the CLI:

```bash
orvano storage buckets create --name avatars --max-file-size 5242880 --allowed-mime-types image/png --allowed-mime-types image/jpeg --no-public
orvano storage buckets list
```

| Field | Rules |
| --- | --- |
| `name` | 1 to 63 lowercase letters, digits, `-` and `_`, starting with a letter or digit; never changes |
| `max_file_size` | Bytes, default 50 MiB, at most the server's `Storage:MaxFileSize` (5 GiB by default) |
| `allowed_mime_types` | Up to 100 types such as `application/pdf`, or a family such as `image/*`; empty takes every type |
| `public` | `true` serves every file by a plain link to anyone; `false` by default |
| `rules` | `read`, `create`, `update`, `delete`, each a list of principals; empty means closed |

A project holds up to 100 buckets. A new bucket's rules are empty, so app users and guests get `404` `storage.bucket_not_found` until rules open it. An agent token without `admin` may create a bucket but may not send `rules` or `public` (`403` `agent.approval_required`): tell the person which rules to set.

An agent never deletes a bucket. `delete_bucket` only asks: it answers a `pending_approval`, a person approves or rejects it on the Approvals page within 24 hours, and you follow it with `list_pending_approvals`. With an agent token, `orvano storage buckets delete` asks the same way.

## SDK calls

An app user uploads with the user client. Up to 10 MiB goes in one request; above that the SDK switches to a resumable upload (tus, 8 MiB chunks) and resumes after a dropped connection by itself:

<!-- sample: typescript/resumable-upload.ts -->
```ts
// Uploads a large file as a signed in user with the TypeScript SDK. Above 10 MiB, file.upload sends it in chunks
// over tus and resumes after a dropped connection by itself; onProgress shows how far it got, and the address from
// onUploadCreated lets you continue the same file after a page reload. In a browser the file comes from an
// <input type="file">; here a Blob stands in for it, so it runs with Node 26 too:
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... ORVANO_EMAIL=... ORVANO_PASSWORD=... node resumable-upload.ts
// The project needs a bucket named videos whose create rule lets users upload (see File permissions and links).
import { createClient, OrvanoApiError } from "orvano";

const url = process.env.ORVANO_URL;
const project = process.env.ORVANO_PROJECT;
const email = process.env.ORVANO_EMAIL;
const password = process.env.ORVANO_PASSWORD;
if (!url || !project || !email || !password) {
  console.error(
    "Set ORVANO_URL, ORVANO_PROJECT, ORVANO_EMAIL and ORVANO_PASSWORD (a user of the project) first.",
  );
  process.exit(1);
}

const orvano = createClient({ url, project, storage: null });
await orvano.auth.signInWithPassword({ email, password });

// 24 MiB of stand in bytes; a browser app passes the File from its input instead.
const video = new Blob([new Uint8Array(24 * 1024 * 1024)], {
  type: "video/mp4",
});

// Keep the address with the file it belongs to; pass it back as uploadUrl to continue after a reload.
let uploadUrl: string | undefined;
const stopped = new AbortController();

try {
  const stored = await orvano.file.upload(
    "videos",
    { file: video, name: "clips/holiday.mp4", metadata: { trip: "coast" } },
    {
      signal: stopped.signal,
      onUploadCreated: (address) => {
        uploadUrl = address;
      },
      onProgress: ({ sent, total }) => {
        console.log(`${Math.round((sent / total) * 100)}% stored`);
      },
    },
  );
  console.log(`stored ${stored.name}: ${stored.size} bytes, ${stored.sha256}`);
} catch (error) {
  if (error instanceof OrvanoApiError) {
    // 413 and 415 are the bucket's limits; the upload is gone and resending would fail again.
    console.error(`${error.code}: ${error.detail} ${error.hint}`);
  } else {
    // Stopped, or the connection stayed down through every retry: the upload waits on the server until it expires.
    console.error(
      `stopped; continue with uploadUrl ${uploadUrl ?? "(none yet)"}`,
    );
  }
  process.exitCode = 1;
} finally {
  orvano.dispose();
}
```

What to take from it:

- `orvano.file.upload` takes the bucket, the `file` with its `name` and optional `metadata` (a JSON object up to 8 KiB), and options: `resumable` (`"auto"`, `"always"` or `"never"`), `chunkSize`, `onProgress`, `onUploadCreated`, `uploadUrl` and `signal`.
- Keep the address `onUploadCreated` gives you with the file it belongs to, and pass it back as `uploadUrl` after a page reload to continue. One address per file.
- A guest always uploads in one request, since a resumable upload belongs to the caller that made it.
- `413` and `415` are the bucket's limits: resending fails again. A stopped upload waits on the server until it expires (24 hours idle, 7 days at most).
- A signed in user's file is owned by them; they may not upload for someone else.

In Dart and Flutter, `file.upload` takes the same options as named parameters. Use `OrvanoUpload.ranged`, or in Flutter `OrvanoUploadFile.fromFile`, so a large file never sits in memory (`get_doc storage/resumable-uploads`).

Server code uses the admin client with a server key, which skips rules. It lists, downloads, replaces and deletes:

<!-- sample: typescript/upload-file.ts -->
```ts
// Uploads a file to a bucket from your server with the TypeScript SDK, lists the bucket, downloads the file, replaces
// its bytes and deletes it. Run it on your server with Node 26:
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... ORVANO_API_KEY=ork_... node upload-file.ts
// The key needs the scopes storage.read and storage.write, and the project needs a bucket named avatars that accepts
// image/* (create it in the console, or with POST /v1/storage/buckets as a developer).
import { createAdminClient, OrvanoApiError } from "orvano/server";

const url = process.env.ORVANO_URL;
const project = process.env.ORVANO_PROJECT;
const apiKey = process.env.ORVANO_API_KEY;
if (!url || !project || !apiKey) {
  console.error(
    "Set ORVANO_URL, ORVANO_PROJECT and ORVANO_API_KEY (a key with storage.read and storage.write) first.",
  );
  process.exit(1);
}

const admin = createAdminClient({ url, project, apiKey });

// The smallest valid PNG: one transparent pixel. Orvano reads the first bytes, so a PNG stays image/png even if
// the declared type says otherwise.
const pixel = Uint8Array.from(
  atob(
    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==",
  ),
  (c) => c.charCodeAt(0),
);

try {
  const stored = await admin.file.upload("avatars", {
    file: new Blob([pixel], { type: "image/png" }),
    name: "users/ada/avatar.png",
    metadata: { alt: "Ada's avatar" },
  });
  console.log(
    `Stored ${stored.id}: ${stored.size} bytes of ${stored.mime_type}, SHA-256 ${stored.sha256}`,
  );

  for await (const file of admin.file.listAll("avatars", {
    prefix: "users/ada/",
  })) {
    console.log(`  ${file.name} (${file.size} bytes)`);
  }

  const bytes = await admin.file.download("avatars", stored.id);
  console.log(`Downloaded ${bytes.size} bytes`);

  const replaced = await admin.file.replace("avatars", stored.id, {
    file: new Blob([pixel], { type: "image/png" }),
  });
  console.log(`Same ID ${replaced.id}, new SHA-256 ${replaced.sha256}`);

  await admin.file.delete("avatars", stored.id);
  console.log("Deleted.");
} catch (error) {
  if (error instanceof OrvanoApiError) {
    // storage.file_too_large, storage.mime_type_not_allowed, storage.bucket_not_found, ...
    console.error(`${error.code}: ${error.message}`);
    process.exit(1);
  }
  throw error;
}
```

- `admin.file.replace` changes the bytes and keeps the ID, name, metadata and owner. Upload again only for a new file.
- `admin.file.listAll` walks every page; `prefix` keeps names that start with it.
- SDK downloads hold the whole file in memory. For a large file, stream the download endpoint yourself.
- The key lives only on a server, in its environment. Never in app code.

### Links and transforms

A private file reaches a browser through a signed link: anyone holding it may fetch that one file until it expires, with no credential. Only a caller who may read the file can sign it. `expires_in` is in seconds, 1 hour by default and 7 days at most. Replacing or deleting the file voids the link; a rename does not.

A public bucket's file has a plain link with no expiry, built locally by `publicFileUrl`. `public` changes nothing else: listing, reading through the API and signing still follow `read`.

Images (JPEG, PNG, WebP and GIF only) can be served at another size or format with `w`, `h` (1 to 4096), `fit` (`cover`, `contain`, `fill`), `format` (`origin`, `jpeg`, `png`, `webp`) and `q` (1 to 100). An image is never enlarged, and the copy carries no metadata. A signed link with transform options serves only that one copy, so a thumbnail link never exposes the full size photo:

<!-- sample: typescript/transform-images.ts -->
```ts
// Uploads a photo from your server, downloads a 300 pixel wide WebP copy, signs a link that serves only a square
// thumbnail, and builds a public bucket's thumbnail link for an <img> tag. Run it on your server with Node 26:
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... ORVANO_API_KEY=ork_... node transform-images.ts photo.jpg
// The key needs the scopes storage.read and storage.write, and the project needs a bucket named photos.
import { readFile } from "node:fs/promises";

import { createClient } from "orvano";
import { createAdminClient, OrvanoApiError } from "orvano/server";

const url = process.env.ORVANO_URL;
const project = process.env.ORVANO_PROJECT;
const apiKey = process.env.ORVANO_API_KEY;
const photo = process.argv[2];
if (!url || !project || !apiKey || !photo) {
  console.error(
    "Set ORVANO_URL, ORVANO_PROJECT and ORVANO_API_KEY, and name a JPEG, PNG, WebP or GIF file.",
  );
  process.exit(1);
}

const admin = createAdminClient({ url, project, apiKey });

try {
  const stored = await admin.file.upload("photos", {
    file: new Blob([await readFile(photo)]),
    name: "photo.jpg",
  });

  // At most 300 pixels wide, keeping its shape, as WebP. The original is never changed.
  const preview = await admin.file.download("photos", stored.id, {
    w: 300,
    format: "webp",
  });
  console.log(`Preview: ${preview.size} bytes of ${preview.type}`);

  // A link that serves only this transform: change, add or drop a parameter and it answers 404.
  const thumbnail = await admin.file.signUrl("photos", stored.id, {
    w: 200,
    h: 200,
    fit: "cover",
    format: "webp",
    expires_in: 3600,
  });
  console.log(`Signed thumbnail: ${thumbnail.url}`);

  // In a public bucket, anyone may ask for any size by the plain link; publicFileUrl only builds the address.
  const app = createClient({ url, project, storage: null });
  console.log(
    `Public thumbnail: ${app.publicFileUrl("photos", stored.id, { width: 200, height: 200, format: "webp" })}`,
  );
  app.dispose();
} catch (error) {
  if (error instanceof OrvanoApiError) {
    // storage.transform_unsupported, storage.image_too_large, storage.transform_busy, ...
    console.error(`${error.code}: ${error.message}`);
    process.exit(1);
  }
  throw error;
}
```

- `admin.file.download` with `w` and `format` answers a copy; the stored file never changes.
- `admin.file.signUrl` with transform options signs exactly that transform. A user client signs the same way, for files the user may read.
- `app.publicFileUrl` takes `width`, `height`, `fit`, `format` and `quality`, and only builds the address.

From the CLI:

```bash
orvano storage cp me.png avatars:2026/me.png
orvano storage ls avatars:2026/
orvano storage sign avatars:2026/me.png --expires-in 3600
orvano storage sign avatars:2026/me.png --width 200 --height 200 --fit cover --format webp
```

`ls` inside a bucket needs a person's CLI login; with an agent token, `orvano storage files list` lists a bucket's files. Every storage command takes `--json` and `--dry-run`.

### File columns

A `file` column holds a `fil_` ID of a file in one bucket. Add it with a migration that names the bucket:

```json
{
  "type": "add_column",
  "table": "recipes",
  "column": "photo",
  "column_type": "file",
  "bucket": "photos",
  "on_row_delete": "keep"
}
```

The bucket must exist when the migration is planned and applied. `on_row_delete` is `keep` (the default) or `delete`, which deletes the row's file shortly after the row is deleted, if the deleting caller may delete the file. Turning on `delete` for an existing column is destructive and waits for a person when an agent applies it.

<!-- sample: typescript/file-column.ts -->
```ts
// A signed in app user uploads a photo, writes a row that holds the photo's file ID, reads the row back and uses the
// link Orvano answers for it. Run it with Node 26:
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... node file-column.ts
// It expects a bucket photos that lets users upload and read their own files, and a table recipes (title text,
// photo file in the bucket photos) whose rules let users create and read rows.
import { createClient, isOrvanoError, type OrvanoFileLink } from "orvano";

const url = process.env.ORVANO_URL;
const project = process.env.ORVANO_PROJECT;
if (!url || !project) {
  console.error(
    "Set ORVANO_URL to your server's address and ORVANO_PROJECT to your project's ID.",
  );
  process.exit(1);
}

const client = createClient({ url, project, storage: null });
await client.auth.signUpWithPassword({
  email: `ada+${crypto.randomUUID()}@example.com`,
  password: `correct horse ${crypto.randomUUID()}`,
});

// The smallest valid PNG: one transparent pixel.
const pixel = Uint8Array.from(
  atob(
    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==",
  ),
  (c) => c.charCodeAt(0),
);
const stored = await client.file.upload("photos", {
  file: new Blob([pixel], { type: "image/png" }),
  name: "soup.png",
});

// A file column takes the file's fil_ ID. Orvano checks that the file is in the column's bucket and that you may read
// it; otherwise the write answers 422 db.file_not_found and nothing is written.
const recipe = await client.row.create("default", "recipes", {
  title: "Pumpkin soup",
  photo: stored.id,
});

// Every row answers the file as { id, url, expires_at }: a link that needs no credential, ready for an <img>.
const read = await client.row.get("default", "recipes", String(recipe.id));
const photo = read.photo as OrvanoFileLink | null;
if (photo?.url) {
  console.log(`<img src="${photo.url}" alt="Pumpkin soup">`);
  console.log(`The link works until ${photo.expires_at ?? "the file changes"}`);
} else {
  // No link: the file is gone, or you may read the row but not the file.
  console.log(`Photo ${photo?.id ?? "none"} has no link for you.`);
}

try {
  await client.row.create("default", "recipes", {
    title: "Someone else's photo",
    photo: "fil_01jd8x3k9m2n4p5q6r7s8t9v0w",
  });
} catch (error) {
  if (isOrvanoError(error, "db.file_not_found")) {
    console.log("That file is not one you may use in this column.");
  }
}
```

- Upload first, then write the row with the file's ID. Orvano checks the file is in the column's bucket and that the writer may read it; otherwise the write answers `422` `db.file_not_found` and nothing is written.
- Every row read answers the column as `{ id, url, expires_at }` (the `OrvanoFileLink` type): a signed link made for that reader, a public bucket's plain link, or `url: null` when the reader may not read the file or it is gone. Handle `null`.
- A row link lives about an hour; read the row again for a fresh one rather than storing the URL.

## Common mistakes

- Uploading before a bucket exists, or before its rules let users upload: `404` `storage.bucket_not_found`. Create the bucket and set rules first.
- Putting a server key (`ork_`) in browser or mobile code to get past the rules. Users upload with their own session under the bucket's rules; only server code holds a key.
- Ignoring limits: a file over the bucket's `max_file_size`, or over 100 MiB in one request, answers `413` `storage.file_too_large`; a type the bucket refuses answers `415` `storage.mime_type_not_allowed`. Check size and type in the app before uploading, and let the SDK go resumable for large files.
- Trusting the declared type. Orvano sniffs the bytes, and every download is an attachment with a sandbox policy, so never serve user files as pages.
- Storing signed URLs in rows or for long. Store the `fil_` ID (or use a file column) and sign when you show it. Expired links answer `403` `storage.url_expired`.
- Signing links with long lifetimes for private files. A link is a bearer capability: keep it short.
- Transforming files that are not JPEG, PNG, WebP or GIF: `422` `storage.transform_unsupported`. A huge image answers `422` `storage.image_too_large`, and a busy server `503` `storage.transform_busy` with `Retry-After`.
- Holding more than 20 open resumable uploads per caller: `409` `storage.upload_limit_reached`. Continue or cancel old ones.
- Deleting a bucket as an agent: it only asks a person. Do not retry it or delete files one by one instead.

## Before you finish

- [ ] Every bucket the app uses exists with a size limit, allowed types and rules that let the right users read and upload.
- [ ] Large files go through the SDK's resumable upload, and the app shows progress and handles `413` and `415`.
- [ ] Private files are shown through short lived signed links or file column links, and the app handles a `null` link.
- [ ] Types were regenerated after adding a file column, and the app writes `fil_` IDs to it.
- [ ] No server key, agent token or secret is in app code or committed files.
- [ ] The app builds and its own tests pass.
