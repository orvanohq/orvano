// Signs a new user up with an email and a password, signs them in, reads the session, changes the password and
// signs out. Run it with Node 26; it needs no key, as your app would:
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... node password-sign-in.ts
const baseUrl = process.env.ORVANO_URL;
const project = process.env.ORVANO_PROJECT;
if (!baseUrl || !project) {
  console.error(
    "Set ORVANO_URL to your server's address and ORVANO_PROJECT to your project's ID.",
  );
  process.exit(1);
}

type Problem = {
  code: string;
  detail: string;
  hint: string;
  errors?: { field: string; code: string }[];
};
type User = {
  id: string;
  email: string | null;
  email_verified: boolean;
  has_password: boolean;
};
type Session = { id: string; user_id: string; expires_at: string };
type Tokens = {
  access_token: string;
  expires_in: number;
  refresh_token: string;
  session: Session;
  user: User;
};

async function call<T>(
  method: string,
  path: string,
  accessToken?: string,
  body?: unknown,
): Promise<T | undefined> {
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
    const fields = (problem.errors ?? [])
      .map((e) => `${e.field} ${e.code}`)
      .join(", ");
    throw new Error(
      `${problem.code}: ${problem.detail} ${problem.hint} ${fields}`.trim(),
    );
  }
  return response.status === 204 || response.status === 202
    ? undefined
    : ((await response.json()) as T);
}

const email = `ada+${crypto.randomUUID()}@example.com`;
const password = `correct horse ${crypto.randomUUID()}`;

// 1. Sign up. The answer is a signed in session; email_verified stays false until the user opens a verification link.
const signedUp = (await call<Tokens>(
  "POST",
  "/v1/auth/password/sign_up",
  undefined,
  {
    email,
    password,
  },
))!;
console.log(
  `Signed up ${signedUp.user.id}, email verified: ${signedUp.user.email_verified}`,
);

// 2. Sign in on another device. A wrong email or password answers 401 auth.invalid_credentials either way.
let tokens = (await call<Tokens>(
  "POST",
  "/v1/auth/password/sign_in",
  undefined,
  {
    email,
    password,
  },
))!;

// 3. Read the session with the access token.
const current = (await call<{ session: Session; user: User }>(
  "GET",
  "/v1/auth/session",
  tokens.access_token,
))!;
console.log(
  `Session ${current.session.id} ends at the latest at ${current.session.expires_at}`,
);

// 4. Change the password. Every other session of the user ends; this one stays signed in.
const newPassword = `battery staple ${crypto.randomUUID()}`;
await call<void>("POST", "/v1/auth/password/change", tokens.access_token, {
  current_password: password,
  new_password: newPassword,
});
tokens = (await call<Tokens>("POST", "/v1/auth/password/sign_in", undefined, {
  email,
  password: newPassword,
}))!;

// 5. Sign out.
await call<void>("DELETE", "/v1/auth/session", tokens.access_token);
console.log("Changed the password and signed out");
