// Signs a new user up with an email and a password, signs them in, reads the session, changes the password and
// signs out, with the TypeScript SDK. Run it with Node 26; it needs no key, as your app would:
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... node password-sign-in.ts
import { createClient } from "orvano";

const url = process.env.ORVANO_URL;
const project = process.env.ORVANO_PROJECT;
if (!url || !project) {
  console.error(
    "Set ORVANO_URL to your server's address and ORVANO_PROJECT to your project's ID.",
  );
  process.exit(1);
}

const email = `ada+${crypto.randomUUID()}@example.com`;
const password = `correct horse ${crypto.randomUUID()}`;

// Two clients stand for two devices. Outside a browser, `storage: null` keeps each session in memory.
const phone = createClient({ url, project, storage: null });
const laptop = createClient({ url, project, storage: null });

// 1. Sign up. The answer is a signed in session; email_verified stays false until the user opens a verification link.
const signedUp = await phone.auth.signUpWithPassword({ email, password });
console.log(
  `Signed up ${signedUp.user.id}, email verified: ${signedUp.user.email_verified}`,
);

// 2. Sign in on another device. A wrong email or password answers 401 auth.invalid_credentials either way.
await laptop.auth.signInWithPassword({ email, password });

// 3. Read the session. The SDK sends the access token and refreshes it when it runs low.
const current = await laptop.auth.getSession();
console.log(
  `Session ${current.session.id} ends at the latest at ${current.session.expires_at}`,
);

// 4. Change the password. Every other session of the user ends (the phone's too); this one stays signed in.
await laptop.auth.changePassword({
  current_password: password,
  new_password: `battery staple ${crypto.randomUUID()}`,
});

// 5. Sign out: the session ends on the server and the SDK forgets it.
await laptop.auth.endSession();
console.log("Changed the password and signed out");
