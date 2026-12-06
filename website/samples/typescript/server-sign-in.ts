// Signs a user in from your own backend: creates the user, starts a session, reads it with the access token,
// refreshes it and signs out. Run it on your server with Node 26:
// ORVANO_URL=https://orvano.example.com ORVANO_API_KEY=ork_... ORVANO_PROJECT=prj_... node server-sign-in.ts
// The key needs the scopes auth.read and auth.write.
const baseUrl = process.env.ORVANO_URL;
const apiKey = process.env.ORVANO_API_KEY;
const project = process.env.ORVANO_PROJECT;
if (!baseUrl || !apiKey || !project) {
  console.error(
    "Set ORVANO_URL to your server's address, ORVANO_API_KEY to a server key with auth.write, and ORVANO_PROJECT to its project.",
  );
  process.exit(1);
}

type Problem = { code: string; detail: string; hint: string };
type User = { id: string; email: string | null };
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
  headers: Record<string, string>,
  body?: unknown,
): Promise<T | undefined> {
  const response = await fetch(new URL(path, baseUrl), {
    method,
    headers: {
      "Orvano-Project": project!,
      ...(body === undefined ? {} : { "Content-Type": "application/json" }),
      ...headers,
    },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  if (!response.ok) {
    const problem = (await response.json()) as Problem;
    throw new Error(`${problem.code}: ${problem.detail} ${problem.hint}`);
  }
  return response.status === 204 ? undefined : ((await response.json()) as T);
}

const asServer = { Authorization: `Bearer ${apiKey}` };

// 1. Your backend has checked who the user is (your own sign in); Orvano records the user.
const user = (await call<User>("POST", "/v1/users", asServer, {
  email: "ada@example.com",
}))!;

// 2. Start a session for them. Hand both tokens to your app; keep the refresh token somewhere safe.
let tokens = (await call<Tokens>(
  "POST",
  `/v1/users/${user.id}/sessions`,
  asServer,
  {},
))!;
console.log(
  `Signed in ${user.id}, session ${tokens.session.id}, access token valid for ${tokens.expires_in} s`,
);

// 3. The app calls client endpoints with the access token.
const current = (await call<{ session: Session; user: User }>(
  "GET",
  "/v1/auth/session",
  { Authorization: `Bearer ${tokens.access_token}` },
))!;
console.log(`The session ends at the latest at ${current.session.expires_at}`);

// 4. Before the access token expires, swap the refresh token for a new pair. Keep only the newest refresh token.
tokens = (await call<Tokens>(
  "POST",
  "/v1/auth/sessions/refresh",
  {},
  {
    refresh_token: tokens.refresh_token,
  },
))!;

// 5. Sign out: the session ends at once, for both tokens.
await call<void>("DELETE", "/v1/auth/session", {
  Authorization: `Bearer ${tokens.access_token}`,
});
console.log("Signed out");
