// Emails a six digit sign in code, signs in with the code you type, reads the session and signs out. Run it with
// Node 26; it needs no key, as your app would:
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... ORVANO_EMAIL=ada@example.com node passwordless-sign-in.ts
import { createInterface } from "node:readline/promises";

const baseUrl = process.env.ORVANO_URL;
const project = process.env.ORVANO_PROJECT;
const email = process.env.ORVANO_EMAIL;
if (!baseUrl || !project || !email) {
  console.error(
    "Set ORVANO_URL to your server's address, ORVANO_PROJECT to your project's ID and ORVANO_EMAIL to an inbox you can read.",
  );
  process.exit(1);
}

type Problem = { code: string; detail: string; hint: string };
type User = { id: string; email: string | null; email_verified: boolean };
type Session = {
  id: string;
  user_id: string;
  sign_in_method: string;
  expires_at: string;
};
type Tokens = {
  access_token: string;
  expires_in: number;
  refresh_token: string;
  session: Session;
  user: User;
};

async function call(
  method: string,
  path: string,
  accessToken?: string,
  body?: unknown,
): Promise<Response> {
  const response = await fetch(new URL(path, baseUrl), {
    method,
    headers: {
      "Orvano-Project": project!,
      ...(accessToken === undefined
        ? {}
        : { Authorization: `Bearer ${accessToken}` }),
      ...(body === undefined ? {} : { "Content-Type": "application/json" }),
    },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  if (!response.ok) {
    const problem = (await response.json()) as Problem;
    throw new Error(`${problem.code}: ${problem.detail} ${problem.hint}`);
  }
  return response;
}

// 1. Email a code. The answer is 202 whether or not a user has the email. Within a minute of the last code
//    nothing is sent, and Retry-After says how many seconds to wait.
const sent = await call("POST", "/v1/auth/passcode", undefined, { email });
const retryAfter = sent.headers.get("Retry-After");
console.log(
  retryAfter === null
    ? `Sent a code to ${email}`
    : `A code went out less than a minute ago; ask again in ${retryAfter} seconds`,
);

// 2. Type the code from the email. Spaces and hyphens are fine; five wrong tries end the code.
const prompt = createInterface({
  input: process.stdin,
  output: process.stdout,
});
const code = await prompt.question("Code: ");
prompt.close();

// 3. Sign in. The first sign in creates the user, with a verified email and no password.
const tokens = (await (
  await call("POST", "/v1/auth/passcode/sign_in", undefined, { email, code })
).json()) as Tokens;
console.log(
  `Signed in as ${tokens.user.id}, email verified: ${tokens.user.email_verified}`,
);

// 4. Read the session with the access token.
const current = (await (
  await call("GET", "/v1/auth/session", tokens.access_token)
).json()) as { session: Session; user: User };
console.log(
  `Session ${current.session.id} (${current.session.sign_in_method}) ends at the latest at ${current.session.expires_at}`,
);

// 5. Sign out.
await call("DELETE", "/v1/auth/session", tokens.access_token);
console.log("Signed out");
