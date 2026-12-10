// A signed in user uploads a private file, signs a link to it that works for ten minutes, and fetches the link with
// plain fetch and no credential, as an <img> tag or an email reader would. Run it with Node 26; it needs no key:
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... node signed-url.ts
// The project needs email and password sign in turned on, and a bucket named documents whose rules let users upload
// and owners read (see set-bucket-rules.ts).
import { createClient, OrvanoApiError } from "orvano";

const url = process.env.ORVANO_URL;
const project = process.env.ORVANO_PROJECT;
if (!url || !project) {
  console.error(
    "Set ORVANO_URL to your server's address and ORVANO_PROJECT to your project's ID.",
  );
  process.exit(1);
}

const orvano = createClient({ url, project, storage: null });
await orvano.auth.signUpWithPassword({
  email: `ada+${crypto.randomUUID()}@example.com`,
  password: `correct horse ${crypto.randomUUID()}`,
});

try {
  // The upload is owned by the signed in user; a user may not upload for someone else.
  const stored = await orvano.file.upload("documents", {
    file: new Blob(["Ada's private notes"], { type: "text/plain" }),
    name: "notes.txt",
  });
  console.log(`Stored ${stored.id}, owned by ${stored.owner_id}`);

  // Only someone who may read the file can sign it. The link is good for expires_in seconds (1 hour by default,
  // at most 7 days), and replacing or deleting the file voids it.
  const signed = await orvano.file.signUrl("documents", stored.id, {
    expires_in: 600,
  });
  console.log(`Link good until ${signed.expires_at}`);

  // Anyone holding the link can fetch it: no token, no project header.
  const response = await fetch(signed.url);
  console.log(`${response.status}: ${await response.text()}`);
} catch (error) {
  if (error instanceof OrvanoApiError) {
    // storage.bucket_not_found, storage.permission_denied, storage.file_not_found, ...
    console.error(`${error.code}: ${error.message}`);
    process.exit(1);
  }
  throw error;
}
