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
