---
name: orvano-auth-nextjs
description: Use when you add sign up, sign in, sign out or the user's session to a Next.js App Router app on Orvano. Sets up the orvano/next proxy, route handlers and provider, signs users in and out in Server Actions, reads the session in Server and client components, and lands emailed links safely.
license: MIT
compatibility: Needs an Orvano server, CLI and SDKs from the same release. An installed copy names that release in metadata.orvano-version.
---

# Sign users in to a Next.js app

The `orvano` package has helpers for Next.js 16 and later with the App Router. The session lives in two httpOnly `__Host-` cookies that no script on the page can read. The refresh token only ever travels between your Next.js server and Orvano; the browser holds a short lived access token in memory and never stores it.

| Import | For |
| --- | --- |
| `orvano/next` | Server code: `createServerClient`, `createRouteHandlers` and `<OrvanoProvider>` for the root layout |
| `orvano/next/proxy` | The app's `proxy.ts`: `orvanoProxy`, which keeps the cookies fresh |
| `orvano/next/client` | Client components: `useOrvano` and `useSession` |

## When to use

- The app is a Next.js App Router app and needs sign up, sign in, sign out, password reset, magic links or the signed in user on a page.
- A page or a Server Action must act as the signed in user.
- Use `orvano-auth-flutter` for a Flutter app, and `orvano-quickstart` if the project is not set up yet. A plain browser app without Next uses the TypeScript SDK's `createClient`: read `get_doc sdks/typescript`.
- Work that is not done as a user (an admin page, a job) uses a server key from `orvano/server`, not these helpers.

## Before you write code

1. Read which sign in methods are on with the MCP tool `get_auth_config`, or `orvano auth methods get`. Turn on what the app needs with `configure_auth` (an agent token needs the admin scope; without it, ask the person to switch them on in the console and name the switches).
2. Magic link, passcode, verification and reset emails need SMTP. If a send answers `auth.email_not_configured`, a person sets SMTP up (see the `orvano-email` skill).
3. The app's origin must be a `web` platform of the project, or the browser cannot read Orvano's answers and every `redirect_url` is refused with `request.validation_failed`. Ask the person to add it in the console under the project's **Platforms**, or with their go ahead run `orvano platforms create` while the CLI is signed in as a developer (an agent token cannot add platforms). Register every origin the app runs on: production, each preview address and local dev. There are no wildcards. On `localhost` an origin without a port matches every port.

```bash
orvano auth methods get
orvano platforms list
orvano platforms create --type web --name web --identifier https://app.example.com
```

4. Install the SDK at the server's release (`npm install orvano@next` until the first stable release) and set two variables in `.env.local`:

```dotenv
NEXT_PUBLIC_ORVANO_URL=https://orvano.example.com
NEXT_PUBLIC_ORVANO_PROJECT=prj_01hzy...
```

Next writes `NEXT_PUBLIC_` values into the build, so set them before `next build`. If the Next.js server reaches Orvano by another address (a service name inside Docker Compose, say), also set `ORVANO_URL`: the server helpers use it first and the browser never sees it.

## SDK calls

Wire up the proxy, the route handlers and the provider once; sign in works end to end only when all three exist. Then use the helpers.

### 1. The proxy

`proxy.ts` sits beside `app/`. Before a page renders it refreshes the session when the access token cookie is missing or has under a minute left, and writes both cookies again:

<!-- sample: next/proxy.ts -->
```ts
// proxy.ts, at the root of your app (beside app/).
import type { NextRequest } from "next/server";
import { orvanoProxy } from "orvano/next/proxy";

// Refreshes the session cookies before a page renders.
export function proxy(request: NextRequest) {
  return orvanoProxy(request);
}

// Every path but Next's assets and files with an extension. Keep it a literal: Next reads it at build time.
export const config = {
  matcher: [
    "/((?!_next/static|_next/image|favicon\\.ico|.*\\.[A-Za-z0-9]+$).*)",
  ],
};
```

- Keep `matcher` a literal: Next reads it at build time.
- If the app's proxy also redirects, rewrites or handles locales, do it in the `respond` option of `orvanoProxy`, building the response from the request headers it hands you (`get_doc sdks/nextjs`, "The proxy").

### 2. The route handlers and the provider

- Add `app/api/orvano/[action]/route.ts` whose only line exports `GET` and `POST` from `createRouteHandlers`. It answers `POST /api/orvano/token` and `POST /api/orvano/sign-out` to the app's own pages only. With a Next `basePath`, or the file elsewhere, pass the browser path as `apiPath` to both `createRouteHandlers` and `<OrvanoProvider>`.
- Wrap `children` in `<OrvanoProvider>` from `orvano/next` in the root `app/layout.tsx`. It reads the two `NEXT_PUBLIC_` variables, reads no cookie (static pages stay static) and makes one browser client.

### 3. Sign up, sign in and sign out in Server Actions

Every call that starts or ends a session runs on the server, in a Server Action or a Route Handler, where Next lets the helpers write cookies:

<!-- sample: next/actions.ts -->
```ts
// app/sign-in/actions.ts: sign in and out run in Server Actions, which may write cookies.
"use server";

import { redirect } from "next/navigation";
import { isOrvanoError } from "orvano";
import { createServerClient } from "orvano/next";

export type SignInState = { error: string | null };

export async function signIn(
  _: SignInState,
  form: FormData,
): Promise<SignInState> {
  const orvano = await createServerClient();
  try {
    // Both cookies are written here; the answer's access_token and refresh_token are null.
    await orvano.auth.signInWithPassword({
      email: String(form.get("email") ?? ""),
      password: String(form.get("password") ?? ""),
    });
  } catch (error) {
    return {
      error: isOrvanoError(error) ? error.detail : "Something went wrong.",
    };
  }
  redirect("/account");
}

export async function signOutEverywhere(): Promise<void> {
  const orvano = await createServerClient();
  // Deletes both cookies; throws when Orvano did not confirm that every session ended.
  await orvano.session.signOut({ everywhere: true });
  redirect("/");
}
```

- `createServerClient` answers a client that acts as the user of the current request. It reads the request's cookies, so never call it inside `"use cache"`: a cached result would show one user's data to another.
- A call that starts a session (`signInWithPassword`, `signUpWithPassword`, `resetPassword`, the passcode and magic link sign ins) writes both cookies before it returns and answers `access_token` and `refresh_token` as `null`, so the action may return the result to the page.
- Sign up is the same shape as the sample with `signUpWithPassword`; pass `redirect_url`, a page of the app on a registered origin, to email a verification link. A second sign up with a known email answers `409` `user.email_taken`.
- `orvano.session.signOut` ends the session at Orvano and always deletes both cookies. With `everywhere: true` it ends every session of the user and throws `sdk.session_unavailable` when Orvano could not confirm that.
- Show `error.detail` or your own text from the error's `code`; branch with `isOrvanoError`, never on the message.

### 4. The session in Server Components

In a Server Component, the server client's session get method answers `{ user, session }`, or `null` when no one is signed in; redirect to the sign in page on `null`. Calls for the same token in one render share one request. Server Components never refresh: the proxy did that first, and a token that is still expired throws `auth.token_expired`. A sign in or sign out called from a Server Component throws `sdk.cookies_read_only`; move it to a Server Action.

### 5. Email links

Magic link, verification and reset emails link to the app with `orvano_token` and `orvano_action`. Point `redirect_url` at a landing page that signs in only when the user presses a button, because mail scanners open links and would spend them:

<!-- sample: next/confirm-page.tsx -->
```tsx
// app/auth/confirm/page.tsx: where magic link emails land. Signing in waits for the button, so a mail scanner
// that opens the link signs nobody in.
import type { Metadata } from "next";
import { redirect } from "next/navigation";
import { createServerClient } from "orvano/next";

// Keeps the token out of the Referer header of anything this page loads.
export const metadata: Metadata = { referrer: "no-referrer" };

async function confirm(form: FormData) {
  "use server";
  const orvano = await createServerClient();
  // Reads orvano_token and orvano_action from the form, signs in and writes the cookies.
  await orvano.handleEmailLink(form);
  redirect("/account");
}

export default async function Confirm({
  searchParams,
}: {
  searchParams: Promise<{ orvano_token?: string; orvano_action?: string }>;
}) {
  const { orvano_token = "", orvano_action = "" } = await searchParams;
  return (
    <form action={confirm}>
      <input type="hidden" name="orvano_token" value={orvano_token} />
      <input type="hidden" name="orvano_action" value={orvano_action} />
      <button type="submit">Sign in</button>
    </form>
  );
}
```

`handleEmailLink` reads the token from a form, a URL or `searchParams`. For `magic_link` it signs in and writes the cookies, for `verify_email` it verifies the email, for `reset_password` it answers `{ action, token }` for your reset form (then call the auth client's resetPassword method in a Server Action with the token and the new password). It answers `null` when there is no token. Keep `referrer: "no-referrer"` and show who signed in after the redirect.

### 6. Client components

`useOrvano` answers the browser client and `useSession` answers `{ status, user, session }` with `status` `loading`, `signed_in` or `signed_out`:

<!-- sample: next/client-session.tsx -->
```tsx
// A client component: the session from the provider, a call from the browser, and sign out.
"use client";

import { useRouter } from "next/navigation";
import { useOrvano, useSession } from "orvano/next/client";

export function AccountMenu() {
  const orvano = useOrvano();
  const session = useSession();
  const router = useRouter();

  if (session.status !== "signed_in") {
    return null;
  }

  async function changePassword(current: string, next: string) {
    // The browser client fetches an access token from your token route and calls Orvano directly.
    await orvano.auth.changePassword({
      current_password: current,
      new_password: next,
    });
  }

  async function signOut() {
    await orvano.session.signOut();
    // Server Components render again without the cookies.
    router.refresh();
  }

  return (
    <div>
      <span>{session.user.email}</span>
      <button
        type="button"
        onClick={() => void changePassword("old password", "new password")}
      >
        Change password
      </button>
      <button type="button" onClick={() => void signOut()}>
        Sign out
      </button>
    </div>
  );
}
```

- The browser client gets its access token from the token route and calls Orvano directly. It refuses every sign in, sign up, reset, token refresh and session end with `sdk.server_only` before sending anything; calls that hold no secret, such as `sendMagicLink` and `sendPasswordReset`, work from the browser.
- After `orvano.session.signOut` in a client component, call `router.refresh` so Server Components render without the cookies.
- After a Server Action that signs in or out without navigating, call the refresh method on the session of the client from `useOrvano` so `useSession` catches up. An action that redirects needs nothing.
- Calling the browser client while the page renders on the server throws `sdk.browser_only`.

### Google and Apple

`orvano/next` has no one call for OAuth yet. Start it in a Server Action with the auth client's `startOauth` method, a PKCE challenge and `redirect_url`, keeping the verifier in an httpOnly cookie of your own; on the landing page `handleEmailLink` answers `{ action: "oauth", token }`, and a Server Action posts that token with the verifier to `signInWithOauth`, which sets the cookies. A person sets the provider's keys in the console. Read `get_doc start/google-and-apple-sign-in` before you build it.

### Real client addresses

Sign ins come from the Next.js server's address, so the anonymous rate limit (120 a minute by default) and the auth limits are shared by all users. With a forwarding key (an API key holding only `auth.forward_client_ip`, made by a person) in the server only variable `ORVANO_FORWARDING_KEY`, the helpers send each user's real address. Show `auth.rate_limited` with its `Retry-After` to the user rather than retrying. Read `get_doc start/abuse-protection`.

Further reading: `get_doc sdks/nextjs`, `get_doc start/password-sign-in`, `get_doc start/passwordless-sign-in`, `search_docs` "next.js session cookies".

## Common mistakes

- Signing in from a client component. The browser client refuses with `sdk.server_only`; use a Server Action.
- Signing in or out in a Server Component, which throws `sdk.cookies_read_only`.
- Forgetting the proxy or the route handlers: Server Components then throw `auth.token_expired` once the access token runs out (15 minutes by default), or client components never get a token.
- Putting a server key (`ork_`), a forwarding key, an agent token (`ora_`) or a function secret in a `NEXT_PUBLIC_` variable or in client code. Only the URL and the project ID are public.
- Calling `createServerClient` inside `"use cache"`, or caching a response that sets cookies.
- A `redirect_url` on an origin that is not a registered `web` platform, or on plain `http` outside `localhost`: `400` `request.validation_failed`. Preview deployments each need their own platform.
- Signing in on page load of the magic link landing page. Wait for a button press.
- Branching on error messages instead of codes. `auth.invalid_credentials` covers a wrong password, an unknown email and a user with no password alike; `auth.sign_in_throttled` means five failures locked the email for 15 minutes.
- Testing in Safari over plain http on localhost: it drops the `Secure` cookies there. Run `next dev --experimental-https`, or test in Chrome or Firefox.
- Raising limits or turning sign in methods on yourself without the admin scope. Ask the person.

## Before you finish

- [ ] `proxy.ts`, `app/api/orvano/[action]/route.ts` and `<OrvanoProvider>` in the root layout are all in place.
- [ ] Every sign in, sign up, reset and sign out runs in a Server Action or Route Handler, never in a client or Server Component.
- [ ] Only `NEXT_PUBLIC_ORVANO_URL` and `NEXT_PUBLIC_ORVANO_PROJECT` are public; no server key, forwarding key, agent token or secret is in client code or a committed file.
- [ ] Every origin the app runs on is a `web` platform, and the needed sign in methods are on; you told the person what only they can do.
- [ ] Table and bucket rules the pages rely on are set for signed in users, and types were regenerated after the last schema change (`orvano types --lang ts --out <file>`).
- [ ] The magic link landing page signs in on a button press and sets `no-referrer`.
- [ ] `next build` passes and you signed a test user in and out end to end (`create_test_user` makes one).
