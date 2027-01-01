# 0023. Next.js helpers: `httpOnly` cookie sessions on the app's own host, a proxy that refreshes them, two route handlers, and a browser client that only ever holds the access token

**Date**: 2026-12-06
**Status**: Accepted

> Amended 2026-12-09 by [spec 0036](../0036-typed-models-sdk-queries/index.md): `createServerClient<D>()`, `createServerClientWith<D>()` and `useOrvano<D>()` take an optional `Database` type argument and expose `db`; the sample gains a typed notes page (`examples/next/app/notes/`) with its Playwright and axe steps.

> Amended 2026-12-10 by [spec 0048](../0048-realtime-sdks/index.md): the browser client gains `realtime`, which opens channels only in a browser page (`sdk.browser_only` elsewhere); `orvano/next/client` re-exports the `orvano/react` hooks (`useRealtime`, `usePresence`, `useBroadcast`, `useRealtimeStatus`), and the ESLint import rules let `src/react/` import `react` and the client entry import `../react/`.

## Summary

This spec builds `orvano/next`, the part of the `orvano` npm package for Next.js apps (App Router, Next 16 and later). The user's tokens live in two `httpOnly` cookies on the app's own host (spec 0016's cookie contract), so page scripts can never read the refresh token. `createServerClient()` calls Orvano as the signed in user from Server Components, Server Actions and Route Handlers; sign in and sign out happen only there. A `proxy.ts` helper refreshes the tokens before they run out, two small route handlers give client components a short lived access token and a sign out, and `<OrvanoProvider>` with `useOrvano()` and `useSession()` serves client components. For building, this means a new `src/next/` folder with three entry points (`orvano/next`, `orvano/next/proxy` and `orvano/next/client`), `next` and `react` as optional peer dependencies, a sample app in `examples/next` tested end to end in CI against a real Orvano, and a docs page.

## Requirements

**User stories**:
- As a Next.js developer, I want `await createServerClient()` in a Server Component to read data as the signed in user, so that pages render with the user's data and no client side loading state.
- As a Next.js developer, I want a sign in Server Action that just calls `orvano.auth.signInWithPassword(...)`, so that the session lands in secure cookies with no token code of mine.
- As an end user, I want to stay signed in for weeks without my tokens ever being readable by scripts on the page, so that a script injection cannot steal my long lived session.
- As a Next.js developer, I want client components to call Orvano directly with `useOrvano()`, and to know who is signed in with `useSession()`, so that interactive parts of the app need no extra API routes of mine.
- As a coding agent, I want one obvious place for each job (proxy for refresh, Server Actions for sign in, one route file), so that I wire an app correctly the first time.

**Acceptance criteria**:

*Entry points and configuration*
- **AC-1**: `orvano/next` exports `createServerClient`, `createRouteHandlers` and `OrvanoProvider`; `orvano/next/proxy` exports `orvanoProxy` and imports nothing from React or a client module; `orvano/next/client` exports `useOrvano` and `useSession` with named re-exports only (no `export *`), and its module graph imports nothing from `next/headers.js`, `next/server.js` or a server module of the package (checked by ESLint and by a unit test that walks the imports). Each takes an optional options object; `url` defaults to `process.env.ORVANO_URL`, else `process.env.NEXT_PUBLIC_ORVANO_URL` on the server (the browser only ever gets `NEXT_PUBLIC_ORVANO_URL`), `project` to `process.env.NEXT_PUBLIC_ORVANO_PROJECT`, and `apiPath` to `/api/orvano`. `apiPath` is the path the browser fetches, so an app with a Next `basePath` includes it. A missing or bad `url` or `project` throws `TypeError` naming the option and the environment variable; an `apiPath` that does not start with `/`, ends with `/`, or holds `?`, `#` or `//` throws `TypeError`. The checks are the core's (`checkUrl`, `checkProject`), except that `url: "/"` is refused here (a server has no page origin). Every import of Next in the package uses the file specifiers `next/headers.js`, `next/server.js` and `next/navigation.js`, which resolve under Node ESM as well as in Next's bundlers.
- **AC-2**: Cookies follow spec 0016's contract exactly: `__Host-orvano_access` holds the access token with `Max-Age` equal to the answer's `expires_in`, `__Host-orvano_refresh` holds the refresh token with `Max-Age` equal to the whole seconds from now until the session's `expires_at` (at least 0), both `HttpOnly`, `Secure`, `SameSite=Lax`, `Path=/` and no `Domain`. Deleting a cookie sets it empty with `Max-Age=0` and the same attributes. Whenever the helpers write the pair, they write both in the same response. No other cookie is written, and no helper ever answers the refresh token in a body, a header other than `Set-Cookie`, or a value a page can read.

*The server client*
- **AC-3**: `await createServerClient(options?)` answers every generated client service plus `session` and `handleEmailLink`, built on the core's `createTransport` (`credentials: "omit"`, the core's `retries` and `timeout` options, default 2 and 30000). Its credential reads the current request's cookies through `cookies()` on every call (so a sign in followed by `session.get()` on the same client in one action sees the new session) and sends `Authorization: Bearer <access cookie>` on authenticated calls when the access cookie is present, and nothing otherwise. Every call, authenticated or not, forwards the incoming request's `User-Agent` (from `headers()`, cut to 512 characters) when there is one, so sessions it starts record the user's browser. It holds no session in memory, keeps nothing between requests, and never refreshes: a `401` `auth.token_expired` or `auth.token_invalid` is thrown to the caller. It must not run inside `"use cache"` (the docs say so).
- **AC-4**: A `2xx` answer on the server client that is a token body (the core's `isTokenBody`), from any sign in, sign up, reset or passwordless call that is not a dry run, writes both cookies (AC-2) through `cookies().set`, and the call then answers the body with `access_token` and `refresh_token` set to `null`, so a Server Action that returns the result never sends a token to the browser. Only the `set` and `delete` calls are wrapped in `try`; when Next refuses the write (as it does in a Server Component), the call throws `OrvanoError` with `code` `sdk.cookies_read_only` and a message that says sign in and sign out run in a Server Action or a Route Handler, and the tokens are dropped (the server session idles out; spec 0016's 30 days). A dry run writes nothing and answers the body as is.
- **AC-5**: A `2xx` answer of `auth.end_session` or `auth.end_sessions` on the server client deletes both cookies (in a Server Component, where the delete is refused, it throws `sdk.cookies_read_only` as AC-4). A `401` `auth.session_ended` on an authenticated call deletes both cookies when they can be written and throws as usual; in a Server Component it only throws. `client.session.signOut({ everywhere? })` calls `auth.endSessions()` (everywhere) or `auth.endSession()` with the access cookie when there is one, then deletes both cookies whatever Orvano answered; with `everywhere` it throws the failure (or `OrvanoError` `sdk.session_unavailable` when there was no access cookie to send) after deleting, so the caller knows other devices may still be signed in; a single sign out never throws for Orvano's answer. `client.session.get()` answers `{ user, session }` from `auth.getSession()` sent with the access cookie, or `null` when there is no access cookie or the call answers `401` (any code); other failures throw. Within one Server Component render pass, calls share one request through React `cache`, keyed by the primitives `(url, project, accessToken)` (it does not memoize in Server Actions or Route Handlers). `client.session.getAccessToken()` answers the access cookie's value or `null`. Nothing on the server client answers the refresh token.
- **AC-6**: `client.handleEmailLink(input)` takes a `URL`, a URL string (a relative one is read against `http://localhost`, since only its query matters), a `URLSearchParams`, a `FormData` or a Next `searchParams` object (for an array value, the first item), reads `orvano_token` and `orvano_action`, and answers `null` without a request when there is no token. For `magic_link` it calls `auth.signInWithMagicLink({ token })` (cookies written by AC-4) and answers `{ action: "magic_link", user }`; for `verify_email` it calls `auth.verifyEmail({ token })` and answers `{ action: "verify_email", user }`; for `reset_password`, and any other action, it answers `{ action, token }` without a request (`action` is `null` when the link has none). A failed call throws its `OrvanoApiError`.

*The proxy*
- **AC-7**: `await orvanoProxy(request, options?)`, called from the app's `proxy.ts`, answers a `NextResponse`. It passes through untouched (no refresh, no cookie change) a request under `apiPath` (compared with `nextUrl.basePath + nextUrl.pathname`), a prefetch (`Next-Router-Prefetch: 1`, or `Sec-Purpose` or `Purpose` holding `prefetch`), a request with no refresh cookie, and one whose access cookie's `exp` claim (read from the token's payload without checking the signature, for timing only) is 60 seconds or more ahead. Otherwise (no access cookie, under 60 seconds left, or a payload it cannot read) it refreshes: `auth.refreshSession({ refresh_token })` server to server with the request's `User-Agent`. The response comes from `options.respond(requestHeaders)` when given (for an app's own redirects, rewrites or locale handling), else `NextResponse.next({ request: { headers: requestHeaders } })`; after a successful refresh `requestHeaders` carries the new pair in its `cookie` header, so Server Components, Server Actions and Route Handlers of this same request read the new tokens. On the response it sets both cookies (AC-2) and `Cache-Control: private, no-store`, so a cache in front of the app never stores one user's `Set-Cookie`. The sample and the docs use the literal `export const config = { matcher: ["/((?!_next/static|_next/image|favicon\\.ico|.*\\.[A-Za-z0-9]+$).*)"] }` (every path but Next's assets and files with an extension); it must be a literal, because Next reads `config` at build time and ignores imported values. (Amended 2026-12-06 during the build: an exported `orvanoMatcher` constant was dropped for that reason.)
- **AC-8**: A refresh that answers `401` `auth.refresh_token_invalid`, `auth.refresh_token_reused` or `auth.session_ended` deletes both cookies on the response (with `Cache-Control: private, no-store`) and removes both from `requestHeaders`, so the request renders signed out. Any other failure (no answer, a timeout, `429`, `5xx`) leaves the cookies untouched and forwards the request as it came, and for the next 5 seconds that process skips refreshing that refresh token (a failure memo), so an Orvano outage does not slow every navigation. The proxy's refresh budget is 3 seconds in all (one attempt, then retries on no answer, a timeout, `429`, `502`, `503` and `504` with the core's `backoff` and `Retry-After` rules while time remains, each attempt's timeout cut to what remains). Refreshes for the same refresh token in one process share one call while it is in flight, through a map kept on `globalThis[Symbol.for("orvano.next.refresh")]` so the proxy and route handler bundles share it; across processes, spec 0016's 10 second reuse grace answers every duplicate with the same pair. A refresh never throws out of `orvanoProxy`. When the proxy refreshed and the handler of the same request also writes the cookies (a sign in or sign out Server Action), the handler's later `Set-Cookie` wins in the browser.

*The route handlers*
- **AC-9**: `createRouteHandlers(options?)` answers `{ GET, POST }` for one dynamic route file at `app/<apiPath without basePath>/[action]/route.ts` (default `app/api/orvano/[action]/route.ts`); the action is read from the URL's last path segment. `POST <apiPath>/token` (no body; one is ignored) refreshes as AC-7 does when the access cookie is missing or has under 60 seconds left and a refresh cookie exists (writing the cookies on its own response), with an 8 second budget; a refresh that worked answers at once from its own `user` and `session`, with the new cookies. Otherwise it calls `auth.getSession()` with the access token it has (8 second timeout, one retry on a retryable failure). A `401` `auth.token_expired` or `auth.token_invalid` from that read refreshes once (a revoked signing key or a clock gap) and answers from that. (Amended 2027-01-01: no read follows a refresh, so the new cookies never wait for another answer and are never lost to one that fails.) It answers `200` `{ "access_token", "expires_in", "user", "session" }` (`expires_in` is the whole seconds left on the access token, from its `exp`). It deletes both cookies and answers `200` `{ "access_token": null, "expires_in": null, "user": null, "session": null }` only when there are no cookies, a refresh answers a sign out code (AC-8), or the read answers `401` `auth.session_ended`. Any other failure answers `503` problem JSON `sdk.session_unavailable` with the cookies untouched.
- **AC-10**: `POST <apiPath>/sign-out` with an optional JSON body `{ "everywhere": true }` calls `auth.endSessions()` (everywhere) or `auth.endSession()` with the access cookie (refreshing first, as AC-9, when the access token is missing or near expiry and a refresh cookie exists), and deletes both cookies whatever Orvano answered. It answers `204`, except that with `everywhere` it answers `503` `sdk.session_unavailable` (cookies still deleted) when Orvano did not confirm the sign out; its `hint` says to sign in again and then sign out everywhere, since a second try without cookies ends nothing (amended 2027-01-01). With no cookies it calls nothing and answers `204`.
- **AC-11**: Both `POST` actions refuse a request that is not same origin with `403` problem JSON `sdk.cross_site_request` and do nothing: when `Sec-Fetch-Site` is present it must be `same-origin`; otherwise `Origin` must be present and its host must equal the request's `X-Forwarded-Host` (first value) or else `Host`. The sign out body is read as text whatever its `Content-Type`: empty means `{}`; over 1024 bytes, not JSON, not an object, or holding any key but `everywhere` or a non boolean `everywhere` answers `400` `request.validation_failed`. Any other action answers `404`; `GET` on `token` or `sign-out` answers `405` with `Allow: POST`; both as problem JSON. Every answer carries `Cache-Control: no-store`. Problem bodies follow spec 0006 (`type`, `title`, `status`, `detail`, `code`, `hint`).

*Client components*
- **AC-12**: `<OrvanoProvider>` from `orvano/next` is a synchronous Server Component taking optional `url`, `project` and `apiPath` and `children`; it reads `NEXT_PUBLIC_ORVANO_URL` and `NEXT_PUBLIC_ORVANO_PROJECT` (never `ORVANO_URL`) when not given, reads no cookie and no header (so a page that uses it stays static), and renders the package's `"use client"` component that makes one browser client for the app. `useOrvano()` and `useSession()` outside the provider throw `OrvanoError` naming `<OrvanoProvider>`. During server rendering the browser client sends nothing: `useSession()` answers `{ status: "loading" }`, and any call throws `OrvanoError` `sdk.browser_only`.
- **AC-13**: `useOrvano()` answers the browser client: every generated client service plus `session` with `get()` (the state or `null`), `getAccessToken()` (fetches a token when it holds none or under 60 seconds remain), `onChange(listener)` (answers a remove function; events `signed_in`, `refreshed`, `signed_out`), `refresh()` and `signOut({ everywhere? })`. It is built on `createTransport` (`credentials: "omit"`) with a credential that, for an authenticated call, uses the access token held in memory, first fetching `POST <apiPath>/token` (same origin, `credentials: "same-origin"`, one attempt with a 10 second timeout) when it holds none or under 60 seconds remain (local expiry from `expires_in`). Tokens are fetched on demand only (no timer). One token fetch runs at a time per client and every waiting call shares it. A `401` `auth.token_expired` or `auth.token_invalid` drops the held token, fetches again (the route refreshes, AC-9) and sends the call once more with the same idempotency key; a second `401` is thrown. (Amended 2027-01-01: a call is sent again only as the user it was first sent as, as spec 0019 AC-10 has it; when the route now answers another user or none, the call throws the answer it already had.) A token answer with `access_token: null` sets the session to signed out and emits `signed_out`; the call is then sent with no credential. A token answer whose session ID differs from the held one emits `signed_in`; the same session with a new token emits `refreshed`. A token fetch that fails (network, `503`) keeps any token that has not expired and otherwise throws `OrvanoNetworkError` or `OrvanoApiError` for calls that need one.
- **AC-14**: The browser client refuses, before sending anything, every call that is not authenticated and whose `ApiCall.secretResponse` is `true` (every sign in, sign up, password reset and passwordless verify), and `auth.refresh_session`, `auth.end_session` and `auth.end_sessions`, by throwing `OrvanoError` with `code` `sdk.server_only` and a message that says sign in and sign out run on the server in a Next.js app (a Server Action with `createServerClient()`, or `session.signOut()`). The core's `OrvanoError` gains an optional readonly `code` for SDK made errors that carry no answer. Sends that hold no secret (a magic link or passcode send, a verification resend, a password recovery send) are allowed. Should a token body ever reach the browser client (a future endpoint), it stores nothing and sets both tokens in the answer to `null` before the caller sees it.
- **AC-15**: `useSession()` answers `{ status: "loading" | "signed_in" | "signed_out", user, session }` (`user` and `session` are `null` unless signed in) and re-renders on every change (`useSyncExternalStore`). The provider asks the token route once after mount, again when the window gains focus and the last answer is over 60 seconds old, again on every pathname change (from `usePathname()`), in either state, starting a new ask once any ask already in flight ends (so a sign in or sign out Server Action that redirects is picked up; amended 2026-12-06 during the build: a 5 second throttle missed a sign in that redirected within 5 seconds of the last answer), and whenever a call answers `401` `auth.session_ended`. `session.refresh()` asks the token route and answers the new state (the docs show it after a Server Action that does not navigate). `session.signOut()` posts `<apiPath>/sign-out`, clears memory, emits `signed_out` and answers once the route answered; it throws when the route could not be reached or answered `503` (memory is cleared anyway); refreshing Server Components afterwards is the app's call (`router.refresh()`), which the docs show.

*Package*
- **AC-16**: `sdks/ts/orvano/package.json` adds `./next`, `./next/proxy` and `./next/client` to `exports` (on `src/`) and `publishConfig.exports` (on `dist/`, with `types`), adds `next` (`>=16.0.0`) and `react` (`>=19.0.0`) as `peerDependencies` marked optional in `peerDependenciesMeta`, and `next`, `react` and `@types/react` as dev dependencies at the console's versions. It still has no `dependencies`. The package has no `.tsx` file: components are `.ts` files that call React's `createElement`, so `node --test` loads every module. The client modules (`src/next/client.ts` and the provider's client component) start with the `"use client"` directive, kept in `dist`. `test:dist` also checks the three new export paths, imports `dist/next/server.js` and `dist/next/proxy.js` in Node (importing must not throw outside a request), checks the directive in the built client modules, and type checks a consumer of all three entries.
- **AC-17**: ESLint keeps `src/` free of `next` and `react` imports and of `process` everywhere except `src/next/`, where `next/headers.js`, `next/server.js`, `react` may be imported and only `process.env.ORVANO_URL`, `process.env.NEXT_PUBLIC_ORVANO_URL` and `process.env.NEXT_PUBLIC_ORVANO_PROJECT` may be read (no other `process` use); a bare `next/headers`, `next/server` or `next/navigation` specifier is refused. Files under `src/next/client/` and `src/next/client.ts` may import `react` and `next/navigation.js` only, and nothing outside `src/next/client/` except `src/core/` and `src/generated/client/`. `src/next/proxy.ts` and its imports may not import `react` or `src/next/client/`.

*Proof*
- **AC-18**: A sample app in `examples/next` (workspace package `@orvano/example-next`, private, Next and React at the console's versions, `orvano` as `workspace:*`, `transpilePackages: ["orvano"]`, plain CSS, no UI library) has: `proxy.ts` with `orvanoProxy` and the literal matcher of AC-7; `app/api/orvano/[action]/route.ts`; a root layout with `<OrvanoProvider>`; `/` (a Server Component saying who is signed in); `/about` (a static page, for the cache test); `/sign-in` with Server Actions for password sign up, password sign in and a magic link send (its `redirect_url` is the request's `Origin` header plus `/auth/confirm`), each form showing the error's `detail` through `useActionState`; `/auth/confirm` (a page with `referrer: "no-referrer"` and a button whose Server Action calls `handleEmailLink(formData)` and redirects to `/account`, showing the error's `detail` for an expired or used link, so a mail scanner opening the link signs nobody in); `/account` (a Server Component that redirects to `/sign-in` when `session.get()` is `null`, and shows the user's email, the session ID, the sign in method and the session's start; plus a client component showing `useSession()`, a button that reads `auth.getSession()` through `useOrvano()`, a sign out button using `session.signOut()` then `router.refresh()`, and a Server Action form that signs out everywhere through `session.signOut({ everywhere: true })` and redirects to `/`). A committed `examples/next/.env` holds placeholders (`NEXT_PUBLIC_ORVANO_URL=http://127.0.0.1:9`, a well formed placeholder project ID) so `pnpm -r build` works with no server; real values come from `.env.local` or the environment. Its pages pass axe (WCAG AA).
- **AC-19**: Unit tests (`node --test`, a fake `fetch`, fake cookie and header stores injected through the internal factories, real `NextRequest`/`NextResponse`) cover AC-1 to AC-17. A Playwright suite in `examples/next/tests/` runs against the shared SDK test server (spec 0020): its config reads `.sdk-test-server.json` (or `ORVANO_TEST_SERVER`), and its `webServer` runs `next build` then `next start -H 127.0.0.1 -p 3100` with `NEXT_PUBLIC_ORVANO_URL` and `NEXT_PUBLIC_ORVANO_PROJECT` from that file, the browser at `http://app.localhost:3100` (the test server's web platform `http://app.localhost` matches any port). Each test makes a random email and password. It checks: password sign up lands on `/account` showing the email from the server; both cookies have the contract attributes and `document.cookie` holds neither; the page HTML and every RSC answer hold no refresh token; the client read works and `useSession()` says signed in; deleting the access cookie and reloading refreshes through the proxy (still signed in, a new refresh cookie, `Cache-Control: private, no-store` on that response, also when the page is `/about`); with the access cookie deleted, the sign out button still clears both cookies; sign out clears both cookies and `/account` redirects to `/sign-in`; a wrong password shows the error; a magic link from Mailpit (`mailpit_url`), through `/auth/confirm` and its button, signs in; signing out everywhere ends the other browser context's session (its next load is signed out); axe passes on every page. It skips with a reason without the test server file and fails when `CI` is set. CI runs it as a step of spec 0020's `sdk-integration` job after installing Playwright's Chromium.
- **AC-20**: The docs site gains `/docs/sdks/nextjs/` in the "SDKs" sidebar group after TypeScript: install, the environment variables, `proxy.ts` with its literal matcher and composing it through `respond`, the route file (and `basePath`), the provider, reading in Server Components, signing in and out in Server Actions (and why tokens answer `null`), the email link landing page with its button, client components (`useOrvano`, `useSession`, sign out then `router.refresh()`, `session.refresh()` after an action that does not navigate), what the browser client refuses and why, that Server Components never refresh and `createServerClient` cannot run in `"use cache"`, `usePathname` and Suspense under `cacheComponents`, the shared server address (rate limits and session IPs, `Api:RateLimits:Anonymous`), local development over `http://localhost` (Safari needs `next dev --experimental-https`), caching (`Cache-Control` on refreshes; never cache a response with `Set-Cookie`), the security model, and `createAdminClient` beside it. Its samples compile in CI through `<Sample>` from `website/samples/next/`. The docs sidebar test lists the page. The SDK README gains a short Next.js section. Every change under *Where this spec changes earlier documents* is applied.

## Decision

**Chosen option**: Option 1: the session in spec 0016's `httpOnly` cookies, refreshed by the app's proxy and by the token route, sign in and sign out only on the server, and the browser holding only the short lived access token in memory.

Everything lives in `sdks/ts/orvano/src/next/` on the core's `createTransport` and the generated services; the core gains only an optional `code` on `OrvanoError`.

**Implementation skills**: `nextjs-app-router-patterns` (`.claude/skills/nextjs-app-router-patterns/`) · `playwright-best-practices` (`.claude/skills/playwright-best-practices/`)

Chosen with the engineer in the design conversation:

- **Client components**: the server hands the browser only the access token (15 minutes), through a same origin route handler; the refresh token never leaves its `httpOnly` cookie. Realtime (feature 52) can use the same token. Runner up: a same origin proxy route so the browser holds no token at all, which sends every call through the app server and leaves WebSockets without a path.
- **Tier**: Beta (session cookies are security critical), so `/test` runs after `/check verify`. Runner up: Alpha as the scope row had it.
- **Sample app**: `examples/next` in the workspace, built in CI and tested with Playwright against the shared test server. Runner up: `templates/next` shaped as the future `orvano init` starter.
- **Sample sign in methods**: password and magic link. Runner up: password only.
- **Next.js versions**: 16 and later (`proxy.ts`, Node runtime, React 19). Runner up: 15 and 16, which adds the Edge runtime and a second Next version to test.
- **Browser sign in**: refused; sign in, sign up and sign out run on the server, so the refresh token never sits in page memory. Runner up: the browser hands a token answer to a route that sets the cookies, which passes the refresh token through page scripts once.
- **Server Components**: never refresh, because a rotated refresh token they cannot save would trip reuse detection and end the session; an expired token reads as signed out. Runner up: refresh in memory only, which ends sessions 10 seconds later.
- **Shared server address**: documented, not solved here; the SDK forwards `User-Agent`, and trusted forwarding of the end user's address goes to feature 27. Runner up: a trusted forwarding header with a server key now, which widens this feature into the server and the contract.

Calls made while writing, each with its runner up (reasoning in `rationale.md`):

- **No server client refresh at all**, not only in Server Components: the proxy runs before every page, Server Action and Route Handler request the matcher covers, and the token route refreshes for the browser, so one refresh path exists per request. Runner up: refresh in Server Actions and Route Handlers when cookies can be written, a second refresh path that races the proxy within one request.
- **Tokens answer `null` from the server client** after they go to cookies, so returning a sign in result from a Server Action is safe. Runner up: answer the real tokens, one `return` away from shipping the refresh token to the browser.
- **Expiry from the token's `exp` claim**, read unverified for timing only, so the cookie contract stays two cookies. Runner up: a third cookie with the expiry, a contract change for a value the token already carries.
- **One route file with two actions** (`token`, `sign-out`) under `apiPath`, default `/api/orvano`, and no `force` flag: the token route checks the token with `auth.getSession` and refreshes on `token_expired` or `token_invalid` itself. Runner up: Server Actions shipped inside the package, which need Next to compile `"use server"` in a dependency and give the browser no plain endpoint for its token.
- **Email links land on an app page with a button** whose Server Action calls `handleEmailLink`, not on a `GET` route that signs in: mail scanners open links, and spec 0021's docs already ask for a button. Runner up: a `GET` callback route, one click shorter and burnt by scanners.
- **The provider reads no cookie**, and the browser asks the token route after mount, so a root layout with `<OrvanoProvider>` keeps static pages static. Runner up: the server provider reads the session and passes it down, which makes every page dynamic.
- **Same origin check by `Sec-Fetch-Site`, else `Origin` against `X-Forwarded-Host` or `Host`**, on top of `SameSite=Lax`. Runner up: a CSRF token, which needs a readable cookie and more code for the same protection.
- **Configuration from options, else `ORVANO_URL` (server only), `NEXT_PUBLIC_ORVANO_URL` and `NEXT_PUBLIC_ORVANO_PROJECT`**, so the server can reach Orvano on an internal address. Runner up: options only, which every app would repeat in four files.
- **Three entry points**: `orvano/next` (server client, route handlers, provider), `orvano/next/proxy` (no React, so the proxy bundle never evaluates a client module) and `orvano/next/client` (hooks, so a client component never pulls a server module). Runner up: one entry with the `react-server` export condition, which `proxy.ts` and test runners do not reliably apply.
- **File specifiers for Next** (`next/headers.js`): `next` has no `exports` map, so bare subpaths fail under Node ESM, where the unit tests and `test:dist` run. Runner up: bare specifiers and a loader hook in tests, which a published package cannot rely on.
- **In process single flight of refreshes on `globalThis`**, plus a 5 second failure memo and a 3 second proxy budget. Runner up: the grace alone, which sends a refresh per parallel request and stalls every navigation for 8 seconds while Orvano is down.
- **No refresh on prefetches**: a prefetch whose response the router drops would rotate the token and lose the new pair. Runner up: refresh on every request, which ends sessions as reuse when prefetches are cancelled.
- **`respond` hook for composition**: the proxy builds the app's own response from the forwarded headers, then adds the cookies and `Cache-Control`. Runner up: the app copies cookies and headers between responses by hand, easy to get wrong.
- **`Cache-Control: private, no-store` on every proxy response that sets or deletes cookies**, since a static page could otherwise be cached with one user's `Set-Cookie`. Runner up: leave caching to the app, a session leak waiting for a CDN.
- **The `__Host-` cookies even in development**: Chromium and Firefox accept `Secure` cookies on `http://localhost` and `*.localhost`, so the contract holds everywhere and only Safari needs `next dev --experimental-https`. Runner up: plain names without `Secure` in development, a second set of names and a production misconfiguration waiting to happen.
- **`OrvanoError.code` optional** for SDK made errors (`sdk.server_only`, `sdk.browser_only`, `sdk.cookies_read_only`, `sdk.session_unavailable`), so apps branch on `code` as they do for answers. Runner up: a message only, which agents would have to parse.
- **Only anonymous secret calls are refused in the browser**, plus refresh and the two sign outs, so a later authenticated secret answer (an MFA enrolment secret) still works in client components. Runner up: refuse every secret call, which would block those.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | What it says now | What it will say |
|---|---|---|
| Design spec, SDK table (`orvano` npm row) | No deps beyond `fetch`/`WebSocket` | Still no runtime dependency; `orvano/next`, `orvano/next/proxy` and `orvano/next/client` have `next` and `react` as optional peer dependencies |
| Spec 0016, *Tokens and formats*, cookie contract | The middleware refreshes when the access token has under 60 seconds left | The proxy (`proxy.ts`, Next 16's name for middleware) and the token route refresh; Server Components and the server client never do (this spec) |
| Spec 0019, *Handed to later specs*, row 25 | `createTransport` with a cookie credential, `storage: null`, its own refresh in middleware, a `./next` export | Done by this spec: no `createClient` is used (the server client has no session store); `./next`, `./next/proxy` and `./next/client` exports; `OrvanoError` gains an optional `code` |
| Spec 0019, *Security model*, *Servers* | Feature 25 makes one user client per request for Next.js | Holds: `createServerClient` reads the request's cookies on every call |
| Spec 0021, *Handed to later specs*, row 25 | A route that lands the magic link and sets the session cookies | An app page with a button whose Server Action calls `handleEmailLink` on `createServerClient()` (mail scanners open links); no `GET` route signs in |
| `docs/scope/sdks.md`, feature 25 | No tier tag | `· Beta` (this spec) |
| `pnpm-workspace.yaml` | `console`, `website`, `sdks/ts/*` | Adds `examples/*` |
| `sdks/AGENTS.md`, root `AGENTS.md` (by `/sync`) | No Next.js entry, no `examples/` | Records `src/next/`, the three entries, the lint carve out, `examples/next` and its e2e command |

### Projects and files this feature creates or changes

| Path | What changes |
|---|---|
| `sdks/ts/orvano/src/next/server.ts` | The `orvano/next` entry: `createServerClient`, `createRouteHandlers`, `OrvanoProvider` and types |
| `sdks/ts/orvano/src/next/proxy.ts` | The `orvano/next/proxy` entry: `orvanoProxy` |
| `sdks/ts/orvano/src/next/client.ts` | The `orvano/next/client` entry (`"use client"`, named re-exports): `useOrvano`, `useSession`, types |
| `sdks/ts/orvano/src/next/` | `config.ts` (options and environment), `cookies.ts` (names, attributes, write and delete, the forwarded `cookie` header), `jwt.ts` (read `exp`), `refresh.ts` (the refresh with its budget, single flight and failure memo on `globalThis`, shared by proxy and route), `server-client.ts` (the credential and a factory taking injected stores), `route-handlers.ts` (actions, same origin check, body rules, problem JSON), `provider.ts` (the Server Component, `createElement`), `errors.ts` (problem JSON helpers) |
| `sdks/ts/orvano/src/next/client/` | `browser-client.ts` (the token credential, refusals, session state, events), `provider-client.ts` (`"use client"`, context, revalidation, `usePathname`), `hooks.ts` |
| `sdks/ts/orvano/src/core/errors.ts` | `OrvanoError` gains `readonly code?: string` |
| `sdks/ts/orvano/package.json`, `tsconfig.build.json`, `eslint.config.mjs`, `scripts/test-dist.mjs`, `README.md` | Exports, optional peers, dev dependencies, the lint carve out, `test:dist` for the new entries, a Next.js section |
| `sdks/ts/orvano/test/next/` | Unit tests |
| `examples/next/` | The sample app, `.env` placeholders, its Playwright suite and config, `README.md` |
| `pnpm-workspace.yaml`, `pnpm-lock.yaml` | `examples/*` |
| `.github/workflows/ci.yml`, `.github/scripts/ci-changes.sh` | The sample's e2e step in `sdk-integration` (Playwright Chromium install, run; the config builds and starts the app); `examples/**` as an input of the web and `sdk-integration` jobs |
| `website/src/content/docs/docs/sdks/nextjs.mdx`, `astro.config.mjs`, `website/samples/next/`, `website/src/components/Sample.astro`, `website/scripts/check-samples.mjs`, `website/package.json`, `website/tests/` | The page, its sidebar entry, the samples and their `tsconfig.json`, `.tsx` in `<Sample>` and the sample check, `next`, `react`, `@types/react` as dev dependencies, the sidebar test |
| `docs/design/spec.md`, specs 0016, 0019, 0021 | Dated amendment notes from the table above |

No server code, contract or generated folder changes, so no contract export or SDK regeneration is needed. If a rebase brings contract changes, regenerate as usual.

### Data model sketch

No database change. The only stored state is the two cookies of AC-2, in the end user's browser:

| Cookie | Value | Lifetime | Written by | Deleted by |
|---|---|---|---|---|
| `__Host-orvano_access` | Access token (ES256 JWS, spec 0016) | `expires_in` (900 s) | Server client on sign in (AC-4), proxy and token route on refresh | Sign out (AC-5, AC-10), a sign out code on refresh (AC-8), `session_ended` (AC-5, AC-9), expiry |
| `__Host-orvano_refresh` | Refresh token (`orr_…`) | Until the session's `expires_at` | Same as above | Same as above |

The browser client keeps in memory only `{ accessToken, expiresAtLocal, user, session }` (never stored). Each server process keeps two short lived maps on `globalThis`: in flight refreshes by refresh token, and failure memos by refresh token (5 seconds).

### State transitions

Browser session status (`useSession`): `loading` → `signed_in` or `signed_out` (first token answer); `signed_in` → `signed_out` (token answer `null`, `session_ended`, `signOut()`); `signed_out` → `signed_in` (a token answer after focus, navigation or `refresh()`); `signed_in` → `signed_in` with `refreshed` (a new access token, same session) or `signed_in` (a different session ID).

### API surface

The package adds no Orvano endpoint. The app gains these two through `createRouteHandlers` (same origin only):

| Endpoint | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `<apiPath>/token` | POST | cookies | `200` `{ access_token, expires_in, user, session }` or all `null`; may set or delete cookies | The refresh cookie | `403` `sdk.cross_site_request`, `503` `sdk.session_unavailable` |
| `<apiPath>/sign-out` | POST | cookies; body `{ everywhere?: boolean }` | `204`; deletes both cookies | The access cookie | `403` `sdk.cross_site_request`, `400` `request.validation_failed`, `503` `sdk.session_unavailable` (everywhere not confirmed) |
| `<apiPath>/<other>` | any | | | | `404`; `405` for `GET` on the two above |

Orvano operations the helpers call: `auth.refresh_session`, `auth.get_session`, `auth.end_session`, `auth.end_sessions`, `auth.sign_in_with_magic_link`, `auth.verify_email` (a unit test checks each exists in the generated client).

Public TypeScript surface:

```ts
// orvano/next
export type NextOptions = {
  url?: string | URL;          // default ORVANO_URL, else NEXT_PUBLIC_ORVANO_URL
  project?: ProjectId;         // default NEXT_PUBLIC_ORVANO_PROJECT
  apiPath?: string;            // default "/api/orvano"; the path the browser fetches
  fetch?: typeof globalThis.fetch;
  retries?: number;            // the core's rules, default 2 (server client calls only)
  timeout?: number;            // the core's rules, default 30000 (server client calls only)
};
export function createServerClient(options?: NextOptions): Promise<ServerClient>;
export type ServerClient = ClientServices & {
  readonly session: {
    get(): Promise<{ user: User; session: UserSession } | null>;
    getAccessToken(): Promise<string | null>;
    signOut(options?: { everywhere?: boolean }): Promise<void>;
  };
  handleEmailLink(input: URL | string | URLSearchParams | FormData | SearchParamsLike): Promise<EmailLinkResult | null>;
};
export type SearchParamsLike = Record<string, string | string[] | undefined>;
export function createRouteHandlers(options?: NextOptions): {
  GET(request: NextRequest): Promise<Response>;
  POST(request: NextRequest): Promise<Response>;
};
export function OrvanoProvider(props: { url?: string; project?: ProjectId; apiPath?: string; children?: ReactNode }): ReactElement;

// orvano/next/proxy
export function orvanoProxy(
  request: NextRequest,
  options?: NextOptions & { respond?: (requestHeaders: Headers) => NextResponse | Promise<NextResponse> },
): Promise<NextResponse>;

// orvano/next/client
export function useOrvano(): BrowserClient;
export function useSession(): BrowserSessionState;
export type BrowserClient = ClientServices & { readonly session: BrowserSession };
export interface BrowserSession {
  get(): { user: User; session: UserSession } | null;
  getAccessToken(): Promise<string | null>;
  onChange(listener: (event: BrowserSessionEvent) => void): () => void;
  refresh(): Promise<BrowserSessionState>;
  signOut(options?: { everywhere?: boolean }): Promise<void>;
}
export type BrowserSessionState =
  | { status: "loading"; user: null; session: null }
  | { status: "signed_in"; user: User; session: UserSession }
  | { status: "signed_out"; user: null; session: null };
export type BrowserSessionEvent =
  | { type: "signed_in" | "refreshed"; user: User; session: UserSession }
  | { type: "signed_out"; user: null; session: null };
```

### Flows

**Proxy** (every request the matcher covers): under `apiPath` or a prefetch: pass → read both cookies → no refresh cookie: pass → access `exp` at least 60 s ahead: pass → failure memo for this refresh token: pass → refresh (single flight, 3 s budget) → `2xx`: build the response from the forwarded headers with the new `cookie`, set both cookies and `Cache-Control: private, no-store` → sign out code: forward without them, delete both, `no-store` → other failure: memo for 5 s, pass unchanged.

**Server Component**: `await createServerClient()` → `session.get()` (one `auth.getSession` per render per token) → render. Never writes.

**Sign in Server Action**: proxy ran first → `await createServerClient()` → `auth.signInWithPassword(...)` → `observe` writes both cookies → answers tokens as `null` → `redirect("/account")` → the provider sees the pathname change and asks the token route.

**Client component call**: `useOrvano().auth.getSession()` → credential has no token or under 60 s left → `POST /api/orvano/token` (the proxy passes it through; the route refreshes itself when needed) → `Authorization: Bearer` → Orvano directly (CORS from the registered web platform, spec 0012).

**Email link**: magic link `redirect_url` → `/auth/confirm?orvano_token=…&orvano_action=magic_link` → the page renders a form with the token and action in hidden fields `orvano_token` and `orvano_action` → the button posts the Server Action → `handleEmailLink(formData)` signs in and writes cookies → redirect.

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Any server call | Orvano URL, project | `options`, else `ORVANO_URL` / `NEXT_PUBLIC_ORVANO_URL`, `NEXT_PUBLIC_ORVANO_PROJECT` |
| Any browser call | Orvano URL, project | Provider props, else `NEXT_PUBLIC_ORVANO_URL`, `NEXT_PUBLIC_ORVANO_PROJECT`, read by the server provider and passed down |
| Authenticated server call | `Authorization` | `__Host-orvano_access` from `cookies()`, read per call |
| Any server call | `User-Agent` | The incoming request's `User-Agent` from `headers()` (proxy and route: `request.headers`), cut to 512 |
| Sign in | Cookie values and `Max-Age` | The token body: `access_token`, `expires_in`, `refresh_token`, `session.expires_at` minus now |
| Proxy, token route | Whether to refresh | The access token's `exp` claim (unverified) against `Date.now()`, the 60 s margin of spec 0016 |
| Proxy, token route | Refresh token | `__Host-orvano_refresh` from the request |
| Proxy | Whether a request is a prefetch | `Next-Router-Prefetch`, `Sec-Purpose`, `Purpose` request headers |
| Proxy | Whether a request is the app's route | `nextUrl.basePath + nextUrl.pathname` against `apiPath` |
| Proxy | Response to decorate | `options.respond(requestHeaders)`, else `NextResponse.next` |
| Token route | `expires_in` | `exp` minus now, whole seconds, at least 0 |
| Token route | `user`, `session` | The refresh answer when it refreshed, else `auth.getSession()` with the access token |
| Browser credential | Local access expiry | Receipt time plus the token route's `expires_in` |
| Provider revalidation | Current path | `usePathname()` from `next/navigation.js` |
| Same origin check | Expected host | `X-Forwarded-Host` (first value), else `Host` |
| React `cache` key | Render memo | `(url, project, accessToken)` |
| Magic link send (sample) | `redirect_url` | The Server Action request's `Origin` header plus `/auth/confirm` |
| `handleEmailLink` | Token, action | `orvano_token`, `orvano_action` from the given input (hidden form fields of the same names in the sample) |
| Sample build | Orvano URL, project | `examples/next/.env` placeholders; e2e: the test server file's `url` and `project` |
| E2E | Email, password, Mailpit | Random per test; `mailpit_url` from the test server file |
| SDK made errors | `code` | `sdk.server_only`, `sdk.browser_only`, `sdk.cookies_read_only`, `sdk.session_unavailable` |
| Route problems | `code` | `sdk.cross_site_request`, `sdk.session_unavailable`, `request.validation_failed` |

### Key invariants

- The refresh token exists only in the `__Host-orvano_refresh` cookie and in server memory for the length of one call; no body, page, RSC payload, log or error ever holds it.
- Only the proxy and the token route (and the sign out route, before ending a session) refresh; the server client, Server Components and the browser never call `auth.refresh_session`.
- A refreshed pair is written to the cookies of the same response that used it, both cookies together, with `Cache-Control: private, no-store`.
- The browser client never sends an anonymous call whose answer holds a session, nor one that refreshes or ends a session.
- `orvano/next/client` never imports a server module; `orvano/next/proxy` never imports React; `src/` outside `src/next/` never imports `next` or `react`.
- Every helper reads the cookies of the current request; nothing caches a session across requests.
- The package still has no runtime dependency.

### Security model

- **Token theft by script**: the refresh token is `httpOnly`; a script injection can read at most the access token the browser client holds (15 minutes) and act while the page is open. Refresh token reuse detection (spec 0016) still guards the refresh token.
- **CSRF**: cookies are `SameSite=Lax`, so cross site `POST`s carry none; both route actions also check `Sec-Fetch-Site` or `Origin`; Server Actions get Next's own origin check. The proxy only refreshes, which is safe on any request.
- **Login CSRF on email links**: an attacker can mail a victim a link to the attacker's account; the landing page's button and the sample's "Signed in as …" line make it visible, as spec 0021's docs say.
- **Cookie scope**: `__Host-` forces `Secure`, `Path=/` and no `Domain`, so subdomains (and Orvano's hosted sites on another domain) cannot read or set them.
- **Caching**: route answers are `no-store`; every proxy response that sets or deletes cookies is `private, no-store`; pages that call `createServerClient` read cookies and are dynamic, so Next never caches a signed in page for others.
- **Shared server address (accepted until spec 0026, which ends it when the app sets `ORVANO_FORWARDING_KEY`; without it the old behavior stays)**: every user's sign in and refresh reaches Orvano from the app server's address, so the anonymous rate limit and the address limiters count them together, and sessions record the server's IP (the browser's `User-Agent` is forwarded). The docs explain raising `Api:RateLimits:Anonymous`; trusted forwarding is feature 27's.
- **Server keys**: none here; `createAdminClient` stays in `orvano/server`.

### Configuration required

- `NEXT_PUBLIC_ORVANO_URL`: the public Orvano URL the browser calls (and the server, when `ORVANO_URL` is unset). Inlined at build time by Next.
- `NEXT_PUBLIC_ORVANO_PROJECT`: the project ID (`prj_…`). Inlined at build time by Next.
- `ORVANO_URL` (optional): an address only the app server uses to reach Orvano (for example inside a Compose network).

No secret. The app must register its origin as a `web` platform of the project (spec 0012) for browser calls and email link redirects.

### Observability

The helpers log nothing (the core's rule). Errors carry `requestId` and `operation`; SDK made errors and route problems carry their `code`. `session.onChange` is the browser hook for an app's own logging.

### Docs site

`/docs/sdks/nextjs/` as AC-20 lists. Samples in `website/samples/next/`: `proxy.ts`, `route.ts`, `layout.tsx`, `page.tsx` (a Server Component read), `actions.ts` (sign in, sign up, sign out Server Actions), `confirm-page.tsx` (the email link landing page), `client-session.tsx` (hooks, sign out, refresh). They type check with their own `tsconfig.json` (JSX, Next and React types, the SDK from the workspace).

### Critical test scenarios

- Config: defaults from each environment variable, `ORVANO_URL` server only, bad `apiPath`, missing project names the variable, verifies **AC-1**
- Cookies: attributes, `Max-Age` from `expires_in` and `expires_at`, delete with the same attributes, both always together, verifies **AC-2**
- Server client: bearer only when authenticated and present, cookies read per call, `User-Agent` forwarded and cut, no refresh on `token_expired`, verifies **AC-3**
- Sign in: cookies written and tokens `null` in the answer; a read only store throws `sdk.cookies_read_only`; a dry run writes nothing, verifies **AC-4**
- Sign out and reads: end session deletes, `session_ended` deletes when writable, `session.signOut` always deletes and throws only for an unconfirmed everywhere, `session.get` `null` on `401`, one request per render, verifies **AC-5**
- Email link: each action, no token, a `searchParams` object, `FormData`, a relative string, an array value, verifies **AC-6**
- Proxy: pass under `apiPath`, on prefetch, without refresh cookie, when fresh; refresh when missing, near expiry or unreadable; forwarded `cookie` header holds the new pair; `respond` gets it and its response gets the cookies and `no-store`; sign out codes delete; a `503` keeps and memos for 5 s; ten parallel requests share one refresh; the 3 s budget, verifies **AC-7**, **AC-8**
- Routes: token answers, refresh on `token_expired` and `token_invalid` from the read, signed out answer only on the named codes, `503` keeps; sign out everywhere and single, a `401` from Orvano still deletes, everywhere unconfirmed answers `503`; cross site by `Sec-Fetch-Site` and by `Origin`, forwarded host, body rules, `GET` and unknown actions, `no-store`, verifies **AC-9**, **AC-10**, **AC-11**
- Provider and browser client: outside provider throws, calls during server rendering throw `sdk.browser_only`, single flight token fetch, early refetch at 59 s, `401` refetch with the same idempotency key, `null` token signs out, refusals send nothing and carry `sdk.server_only`, an authenticated secret call is allowed, events by session ID, revalidation triggers and throttles, verifies **AC-12** to **AC-15**
- Package and lint: `test:dist` on all three entries, the `"use client"` line in `dist`, the import walks of the client and proxy entries, a bare `next/headers` or a `next` import outside `src/next/` fails lint, verifies **AC-16**, **AC-17**
- End to end: the Playwright suite against the real Orvano, verifies **AC-18**, **AC-19**
- Docs: samples compile, sidebar test, verifies **AC-20**

### Handed to later specs

| Feature | What it takes over |
|---|---|
| 24. Google & Apple sign in | On the web the provider's redirect lands on an app page whose Server Action calls the sign in method on `createServerClient()` (sign in only on the server); no `orvano/next` change is expected |
| 27. Auth abuse protection | Trusted forwarding of the end user's address from a server rendered app (a server key may name the client IP), so limits and session IPs see the real user. Done by spec 0026 (AC-16): `ORVANO_FORWARDING_KEY` or `forwardingKey`, with `clientIp` and `trustedProxyHops` |
| 28. User management & labels | An authenticated call with a secret answer is allowed in the browser; one that answers a token body is not stored there (AC-14). Done by spec 0027 (AC-21): no new operation is `client` or has a secret answer, so the browser client needs no change |
| 40. Release pipeline | Publishes the three `next` entries with the rest; the optional peers need no install for non Next users |
| 52. Realtime in the SDKs | The browser client's `session.getAccessToken()` feeds the WebSocket |
| `orvano init --template next` (CLI) and the `orvano-auth-nextjs` agent skill | Start from `examples/next` |

## Build plan

Tracer Bullet: first one thin thread from a password sign in Server Action through the cookies to a Server Component read in the sample app against a local Orvano, then each strand thickened, the browser side next, the end to end suite and docs last.

1. The thread: `config.ts`, `cookies.ts`, `server-client.ts` with the cookie credential, `observe` writing cookies and nulling tokens, `session.get` and `signOut`; the `./next` export; the sample skeleton (layout, `.env`, `/sign-in` password actions, `/account`) run by hand against the AppHost; unit tests on injected stores, satisfies **AC-1**, **AC-2**, **AC-3**, **AC-4**, **AC-5**
2. The proxy: `jwt.ts`, `refresh.ts` with single flight, memo and budget, `orvanoProxy`, `respond` and the forwarded `cookie` header; the `./next/proxy` export; the sample's `proxy.ts`, checked under `next build` and `next dev`, satisfies **AC-7**, **AC-8**
3. The route handlers: `token`, `sign-out`, the same origin check, body rules, problems; the sample's route file, satisfies **AC-9**, **AC-10**, **AC-11**
4. The browser side: `OrvanoError.code`, the browser client with refusals, the provider pair, hooks, revalidation; `./next/client`; the sample's client component, satisfies **AC-12**, **AC-13**, **AC-14**, **AC-15**
5. Email links: `handleEmailLink` on the server client, the magic link send and `/auth/confirm` in the sample, satisfies **AC-6**, **AC-18**
6. The package: optional peers, dev dependencies, the `"use client"` lines in `dist`, `test:dist`, the ESLint carve out and the import walk tests, satisfies **AC-16**, **AC-17**
7. Proof: the sample finished (`/about`, errors, axe, README), the Playwright suite on the shared test server, CI wiring in `sdk-integration` and `ci-changes.sh`, satisfies **AC-18**, **AC-19**
8. Docs: the page, the `website/samples/next/` samples and their check, the sidebar entry and test, the SDK README; the amendment notes, satisfies **AC-20**

## Consequences

**Positive**:
- A Next.js app gets server rendered, signed in pages with a session no page script can steal, in five small files.
- Sign in methods added later (features 24, 28) work with no `orvano/next` change, since tokens are recognized by shape.
- The sample app is a real end to end test of sessions, refresh and CORS in a browser, which no earlier suite had.
- Realtime and the CLI starter have one browser token source and one sample to build on.

**Negative / tradeoffs**:
- A script injection can still use the access token for up to 15 minutes while the page is open.
- Pages that read the session are dynamic (they read cookies), so they cannot be statically cached; static pages stay static, but a static page served through a refresh carries `no-store`.
- Every user's sign ins and refreshes share the app server's address at Orvano until feature 27; busy apps must raise `Api:RateLimits:Anonymous`.
- A Server Component never refreshes, so a route the proxy matcher misses renders signed out once the access token expires.
- A refreshed pair whose response never reaches the browser (an aborted navigation, a closed tab) leaves the browser with the old refresh token; presented again after the 10 second grace, it counts as reuse and ends the session (and fires spec 0016's reuse signal). Skipping prefetches narrows this; it is accepted.
- An app that forgets the proxy keeps working for 15 minutes after each sign in, then pages read as signed out until something refreshes; the docs make the proxy step first.
- Each browser token fetch costs one `auth.getSession` call (on load, on demand when the token nears expiry, on focus after a minute, on every client navigation).
- Safari on plain `http://localhost` refuses the `__Host-` cookies; developers there use `next dev --experimental-https`.
- The `orvano` package now has optional peers, and its dev dependencies grow by Next and React.

**Neutral**:
- `examples/` is a new workspace folder, built by `pnpm -r build` with placeholder values.
- `OrvanoError` gains an optional `code`; existing errors keep theirs.
- Next 15, the Edge runtime and the Pages Router are not supported.

## Follow-up

- [ ] `/sync`: record in `sdks/AGENTS.md` the `src/next/` layout, the three entries, the lint carve out and the e2e command; in root `AGENTS.md` the `examples/` folder and its command.
- [x] Feature 27: trusted forwarding of the end user's address from server rendered apps (see *Handed to later specs*). Done by spec 0026.
- [x] Tell the feature 24 session (Google & Apple sign in) that web sign in in a Next.js app runs on the server through `createServerClient()` (shared notes folder, `feature-25-nextjs-helpers.md`).
