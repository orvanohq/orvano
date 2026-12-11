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
