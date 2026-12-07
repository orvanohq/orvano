// Emails a six digit sign in code, signs in with the code you type, reads the session and signs out, with the
// TypeScript SDK. Run it with Node 26; it needs no key, as your app would:
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... ORVANO_EMAIL=ada@example.com node passwordless-sign-in.ts
import { createInterface } from "node:readline/promises";
import { createClient } from "orvano";

const url = process.env.ORVANO_URL;
const project = process.env.ORVANO_PROJECT;
const email = process.env.ORVANO_EMAIL;
if (!url || !project || !email) {
  console.error(
    "Set ORVANO_URL to your server's address, ORVANO_PROJECT to your project's ID and ORVANO_EMAIL to an inbox you can read.",
  );
  process.exit(1);
}

// Outside a browser, `storage: null` keeps the session in memory.
const orvano = createClient({ url, project, storage: null });

// 1. Email a code. The answer is the same whether or not a user has the email. Within a minute of the last
//    code nothing new is sent, so a quick second run uses the code already in your inbox.
await orvano.auth.sendPasscode({ email });
console.log(`Sent a code to ${email}`);

// 2. Type the code from the email. Spaces and hyphens are fine; five wrong tries end the code.
const prompt = createInterface({
  input: process.stdin,
  output: process.stdout,
});
const code = await prompt.question("Code: ");
prompt.close();

// 3. Sign in. The first sign in creates the user, with a verified email and no password.
const signedIn = await orvano.auth.signInWithPasscode({ email, code });
console.log(
  `Signed in as ${signedIn.user.id}, email verified: ${signedIn.user.email_verified}`,
);

// 4. Read the session. The SDK sends the access token and refreshes it when it runs low.
const current = await orvano.auth.getSession();
console.log(
  `Session ${current.session.id} (${current.session.sign_in_method}) ends at the latest at ${current.session.expires_at}`,
);

// 5. Sign out: the session ends on the server and the SDK forgets it.
await orvano.auth.endSession();
console.log("Signed out");
