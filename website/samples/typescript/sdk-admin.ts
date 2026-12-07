// Uses a server key from your backend with the TypeScript SDK: creates a user, starts a session for them and ends
// it. Run it on your server with Node 26:
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... ORVANO_API_KEY=ork_... node sdk-admin.ts
// The key needs the scope auth.write.
import { createAdminClient } from "orvano/server";

const url = process.env.ORVANO_URL;
const project = process.env.ORVANO_PROJECT;
const apiKey = process.env.ORVANO_API_KEY;
if (!url || !project || !apiKey) {
  console.error(
    "Set ORVANO_URL, ORVANO_PROJECT and ORVANO_API_KEY (a server key) first.",
  );
  process.exit(1);
}

// Make one admin client per request handler or job, from a secret store. It keeps no session, and it throws if
// it ever lands in a browser or a mobile app.
const admin = createAdminClient({ url, project, apiKey });

const user = await admin.user.create({
  email: `ada+${crypto.randomUUID()}@example.com`,
});
const tokens = await admin.user.createSession(user.id, {});
console.log(`Started session ${tokens.session.id} for ${user.id}`);

// End every session of the user, for example after you lock their account.
await admin.user.endSessions(user.id);
console.log(`Ended the sessions of ${user.id}`);
