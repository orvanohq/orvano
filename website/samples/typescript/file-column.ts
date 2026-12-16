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
