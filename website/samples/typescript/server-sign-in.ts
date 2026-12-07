// Signs a user in from your own backend with the TypeScript SDK: creates the user, starts a session, reads it with
// the access token, refreshes it and signs out. Run it on your server with Node 26:
// ORVANO_URL=https://orvano.example.com ORVANO_API_KEY=ork_... ORVANO_PROJECT=prj_... node server-sign-in.ts
// The key needs the scopes auth.read and auth.write.
import { createClientServices, createTransport } from "orvano";
import { createAdminClient } from "orvano/server";

const url = process.env.ORVANO_URL;
const apiKey = process.env.ORVANO_API_KEY;
const project = process.env.ORVANO_PROJECT;
if (!url || !apiKey || !project) {
  console.error(
    "Set ORVANO_URL to your server's address, ORVANO_API_KEY to a server key with auth.write, and ORVANO_PROJECT to its project.",
  );
  process.exit(1);
}

const admin = createAdminClient({ url, project, apiKey });

// 1. Your backend has checked who the user is (your own sign in); Orvano records the user.
const user = await admin.user.create({
  email: `ada+${crypto.randomUUID()}@example.com`,
});

// 2. Start a session for them. Hand both tokens to your app; keep the refresh token somewhere safe.
let tokens = await admin.user.createSession(user.id, {});
console.log(
  `Signed in ${user.id}, session ${tokens.session.id}, access token valid for ${tokens.expires_in} s`,
);

// 3. The app calls client endpoints with the access token: a transport whose credential sends it.
const asUser = createClientServices(
  createTransport({
    url,
    project,
    credential: {
      headers: (call) =>
        call.authenticated && tokens.access_token !== null
          ? { Authorization: `Bearer ${tokens.access_token}` }
          : {},
    },
  }),
);
const current = await asUser.auth.getSession();
console.log(`The session ends at the latest at ${current.session.expires_at}`);

// 4. Before the access token expires, swap the refresh token for a new pair. Keep only the newest refresh token.
tokens = await asUser.auth.refreshSession({
  refresh_token: tokens.refresh_token ?? "",
});

// 5. Sign out: the session ends at once, for both tokens.
await asUser.auth.endSession();
console.log("Signed out");
