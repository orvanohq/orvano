// Signs a new user up with the TypeScript SDK, shows the session, listens for changes and signs out. Run it with
// Node 26, as your app would run it in a browser:
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... node sdk-client.ts
import { createClient, isOrvanoError } from "orvano";

const url = process.env.ORVANO_URL;
const project = process.env.ORVANO_PROJECT;
if (!url || !project) {
  console.error(
    "Set ORVANO_URL to your server's address and ORVANO_PROJECT to your project's ID.",
  );
  process.exit(1);
}

// In a browser the session lives in localStorage; here, outside a page, `null` keeps it in memory.
const client = createClient({ url, project, storage: null });
const stop = client.session.onChange((event) => {
  console.log(
    event.type === "signed_out"
      ? `Signed out (${event.reason})`
      : `Session ${event.type}: ${event.session.user.id}`,
  );
});

const email = `ada+${crypto.randomUUID()}@example.com`;
const password = `correct horse ${crypto.randomUUID()}`;

// Sign up answers a signed in session; the SDK stores it, and every later call carries the access token.
await client.auth.signUpWithPassword({ email, password });
const state = await client.session.get();
console.log(
  `Access token good until ${state?.accessTokenExpiresAt.toISOString()}`,
);

// Problems come back as OrvanoApiError, with a stable code your code can branch on.
try {
  await client.auth.signInWithPassword({ email, password: "not the password" });
} catch (error) {
  if (isOrvanoError(error, "auth.invalid_credentials")) {
    console.log(`Wrong password, as expected: ${error.hint}`);
  } else {
    throw error;
  }
}

// The SDK refreshes the access token by itself; this reads the session with it.
const current = await client.auth.getSession();
console.log(
  `Session ${current.session.id} ends at ${current.session.expires_at}`,
);

// Sign out ends the session on the server and forgets it here.
await client.auth.endSession();
stop();
client.dispose();
