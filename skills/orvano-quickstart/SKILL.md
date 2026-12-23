---
name: orvano-quickstart
description: Use when you start building an app on Orvano, or work in a project for the first time. Connects the app to an Orvano project with the SDK, sets up the CLI and the MCP server, and says which Orvano skill to read for each part of the app.
license: MIT
compatibility: Needs an Orvano server, CLI and SDKs from the same release. An installed copy names that release in metadata.orvano-version.
---

# Start an app on Orvano

Orvano is a self hosted backend: auth, a Postgres database with permission rules, file storage, realtime, functions, email and static sites, behind one server. Your app talks to it through an SDK with two values: the server's URL and the project's ID (`prj_` and 26 characters). Nothing else goes into app code.

## When to use

- You are asked to build an app, a feature or a backend on Orvano and have not set up the project yet.
- You are new to a repository that already uses Orvano (it has `orvano.json`, `.orvano/` or `orvano/migrations/`).
- You are unsure which Orvano skill covers a task: the table at the end says.

## Before you write code

1. Find the server URL and the project ID. Ask the person if `orvano.json`, `.orvano/link.json` or the app's environment do not hold them. Never guess a URL.
2. If the Orvano MCP server is connected, call `get_project_overview` first: it says who you are, what your token may do and which tables exist. Read `orvano://project/config` and `orvano://databases` for the rest, then `orvano://databases/<name>/schema` for the tables of the database you work in (`default` unless the project uses others).
3. If you work through the CLI, check `orvano whoami`. When you are not signed in, ask the person to run `orvano login` (it opens their browser to approve), then link the folder:

```bash
orvano login --url https://orvano.example.com
orvano link --project my-app
orvano context
```

`orvano context` prints the project's tables, buckets, functions and sign in methods as Markdown, which is a quick way to learn the project.

## SDK calls

Install the SDK for the app's platform, at the version of the server's release (the server, the CLI and every SDK of a release share one number; `orvano --version` prints the CLI's). Replace `0.3.0-alpha.3` with that version:

```bash
npm install orvano@next
flutter pub add "orvano_flutter:0.3.0-alpha.3"
dart pub add "orvano:0.3.0-alpha.3"
dotnet add package Orvano.Sdk --prerelease
```

A Flutter app adds only `orvano_flutter`: it exports everything the `orvano` Dart package does.

Create one client with the URL and the project ID, sign a user in, read the session, and branch on error codes. This sample runs in Node; in a browser leave `storage` out and the session lives in `localStorage`:

<!-- sample: typescript/sdk-client.ts -->
```ts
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
```

What to take from it:

- `createClient` takes `url` and `project`; make one client for the app, not one per call. On a server, make one per request with `storage: null`, or use `orvano/server` with a server key.
- Every problem is an error with a stable `code`, a `hint` and a request ID. Branch on the code with `isOrvanoError`, never on the message.
- The SDK stores and refreshes the session itself. Never read, store or send tokens by hand.

## Build in this order

1. Tables first (`orvano-schema-design`), then their rules (`orvano-permissions`). A table with no rules answers nobody.
2. Generate types (`orvano types --lang ts` or `dart`) and use them in the app.
3. Sign in (`orvano-auth-nextjs` or `orvano-auth-flutter`).
4. Then files (`orvano-storage-uploads`), live updates (`orvano-realtime`), server code (`orvano-functions`), email (`orvano-email`) and hosting (`orvano-deploy-site`).
5. When something fails, `orvano-debugging`.

Read a skill with `get_skill` (MCP) or from your skills folder before you start that part.

## Common mistakes

- Putting a server key (`ork_`), an agent token (`ora_`) or a function secret in app code, a `.env` file the app ships, or a public repository. App code holds only the URL and the project ID.
- Creating tables by hand in SQL. Tables change only through migrations: `plan_migration` then `apply_migration`, or `orvano db migrate`.
- Forgetting rules on a new table or bucket, then "fixing" the empty answers by using a server key in the app.
- Adding a Dart or Flutter package without a version: pub.dev also holds an old `0.2.0` from before the first release, which a plain `pub add` picks.
- Writing your own `fetch` calls to `/v1`. The SDK adds the project header, idempotency keys, retries and token refresh for you.
- Guessing an SDK method. Call `search_docs` or read the skill for the area; the docs match the server's version.
- Making changes without a dry run. Every change tool takes `dry_run: true`, and the CLI takes `--dry-run`.

## Before you finish

- [ ] The app reads the server URL and project ID from its configuration, and nothing else secret is in app code or committed files.
- [ ] Every table and bucket the app uses has rules set.
- [ ] Types were regenerated after the last schema change, and the app uses them.
- [ ] The app builds and its own tests pass.
- [ ] You told the person about anything only they can do: approving a plan that drops data, enabling a sign in method, adding a platform origin.
