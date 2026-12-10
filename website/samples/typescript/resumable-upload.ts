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
