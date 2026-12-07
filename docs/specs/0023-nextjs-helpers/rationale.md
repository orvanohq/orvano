# 0023. Next.js helpers: rationale

The decision record behind [index.md](index.md). `/develop` builds from `index.md`; this file says why.

## Context

The design spec promises a Next.js SDK: `orvano/next` with `createServerClient()` for Server Components, Server Actions and Route Handlers, cookie sessions, a middleware that refreshes tokens, and `<OrvanoProvider>` for client components. Spec 0016 moved "web sessions use `httpOnly` cookies" to this feature and fixed the cookie contract (two `__Host-` cookies, `HttpOnly`, `Secure`, `SameSite=Lax`, refresh 60 seconds before expiry, server to server). Spec 0019 built the core every helper sits on: `createTransport` with a pluggable credential, token answers recognized by shape, problem errors and safe retries, and said a server must never share one user client across requests.

Several forces pull against each other. Cookies that scripts cannot read are the point of the feature, yet client components want to call Orvano directly, and realtime (feature 52) will need a token in the browser. Next renders Server Components without the right to set cookies, while Orvano's refresh tokens rotate and treat a stale token presented after a 10 second grace as theft, so any refresh whose result cannot be saved ends the user's session. A refresh must also run at most once per burst of parallel requests (Next prefetches pages in parallel). The App Router splits modules into server and client graphs, and importing `next/headers` from a client component breaks the build, so the package's entry points must respect that line. And every call from a Next server reaches Orvano from one address, which Orvano's rate limits and session records were not designed around.

Mistakes here are account takeovers or silent sign outs: a refresh token readable by page scripts or shipped in a Server Action's return value, a cookie set on a domain where a hosted site can read it, a rotated token lost and the session ended, a page with one user's data cached for another. Not deciding leaves Next.js apps (the design spec's main web story, and the M8 Sites target) without a safe session and features 24 and 52 without a web path to build on.

## Options considered

### Option 1: cookies, a refreshing proxy, server only sign in, and the access token in browser memory (chosen)

The session lives in the two contract cookies. The app's `proxy.ts` refreshes before tokens run out and passes the new pair to the same request. `createServerClient` reads the cookies and writes them only when a sign in or sign out answer passes through it. Client components get a browser client that asks a same origin route for the access token (never the refresh token) and calls Orvano directly; it refuses sign in and sign out, which run in Server Actions.

**Pros**:
- The long lived refresh token is never readable by any page script.
- Client components and later realtime use the SDK directly, with Orvano's own CORS.
- One refresh path per request (the proxy, or the token route for the browser), so no rotation is lost.
- Builds on the core with no change beyond an optional error `code`.

**Cons**:
- A script injection can use the 15 minute access token while the page is open.
- The app needs three small pieces of wiring (proxy, route file, provider).
- The browser asks the route for a token on load and about every 14 minutes, one `auth.getSession` each.

### Option 2: a same origin proxy route, no token in the browser

A catch all route handler in the app forwards every browser call to Orvano with the cookie's token. The browser client targets the app's own origin and holds nothing.

**Pros**:
- No token at all in page memory; the strongest isolation.
- No CORS setup for browser calls (same origin).

**Cons**:
- Every browser call crosses the app server, adding latency and load, and counting at Orvano under the server's address.
- A proxy of arbitrary calls is a CSRF and request smuggling surface the app must guard.
- WebSockets (feature 52) cannot pass through a Route Handler, so realtime needs a second design.

### Option 3: server only calls

The provider exposes only the signed in user, read on the server; client components call Server Actions the app writes for anything that talks to Orvano.

**Pros**:
- The least code in the package and nothing secret in the browser.
- Every call is server to server, easy to reason about.

**Cons**:
- Client components cannot use the SDK, so every interactive call needs an app written Server Action.
- Realtime has no browser path.
- The provider must read cookies, so every page using it becomes dynamic.

### Option 4: readable cookies the browser SDK uses directly

The tokens go in cookies scripts can read (the pattern of several hosted backends), and the browser client reads and refreshes them itself.

**Pros**:
- One session shared by server and browser with no token route.
- Client side sign in just works.

**Cons**:
- Breaks spec 0016's `httpOnly` contract and the scope's done when.
- A script injection steals the long lived refresh token.
- Browser and server refreshes race on one rotating token.

## Rationale

Option 1 is the only one that keeps both promises: the refresh token never meets a page script (the scope's `httpOnly` line, spec 0016's contract), and client components and later realtime can still call Orvano directly. Option 2 buys a smaller gain (no access token in the page) at the price of a proxy for every call and no WebSocket path; Option 3 gives up direct client calls entirely and makes every page dynamic; Option 4 breaks the contract. The remaining risk in Option 1, a stolen access token, is bounded by its 15 minute life and the open page, the same exposure any SPA calling an API with a bearer token accepts.

Rotation drove the refresh rules. A refresh whose new pair cannot be saved is worse than no refresh, because the old token, presented again after 10 seconds, ends the session as theft. Next lets only proxies, Server Actions and Route Handlers set cookies, and the proxy runs before Server Actions and Route Handlers anyway, so refreshing anywhere else adds a racing path for no gain. Hence the proxy and the token route refresh, and nothing else does; a Server Component with an expired token reads as signed out instead of ending the session. In process single flight keeps a burst of prefetches to one refresh; the server's grace covers several processes.

Sign in stays on the server for the same reason the cookies are `httpOnly`: a sign in answer holds the refresh token, so letting the browser receive it would put the token in page memory, however briefly. The browser client refuses those calls before sending anything (by the generated `secretResponse` flag, so new sign in methods are refused with no list to maintain), and the server client nulls the tokens in what it answers, so even a Server Action that returns its result cannot leak them.

The other calls follow from Next's model. Three entry points keep `next/headers` out of client bundles and React out of the proxy bundle without relying on the `react-server` condition, which proxies and test runners do not apply. A provider that reads no cookie keeps static pages static, since reading cookies in a root layout would make the whole app dynamic. The email link lands on a page with a button because mail scanners open links, as spec 0021 already warned. Configuration comes from the conventional `NEXT_PUBLIC_` variables, with a server only `ORVANO_URL` for apps that reach Orvano on an internal network. The shared address problem is real but belongs to the server (it needs a trusted way to name the end user's IP), so it is documented here and handed to feature 27, while the SDK forwards `User-Agent`, which needs no trust.

## Options weighed for smaller calls

The runners up for each call made while writing are listed in `index.md` under *Decision*; the reasoning above covers the load bearing ones. Two more notes:

- **Expiry from `exp`**: the cookie contract has two cookies and no expiry value, and the token's `exp` is exact. Reading it unverified is safe because it only decides when to refresh; Orvano verifies every token it receives. Clock skew between the app server and Orvano only moves the refresh by the skew, inside the 60 second margin.
- **Cross check (2026-12-06, another model)**: 25 findings, all applied. The load bearing ones: Next has no `exports` map, so the package imports `next/headers.js` style specifiers; the sample's `NEXT_PUBLIC_` values are build time, so the e2e builds with the test server's values and the repo build uses placeholders; the token route refreshes on `token_expired` and `token_invalid` instead of signing users out (a revoked signing key would have signed out every Next user); proxy responses that set cookies are `private, no-store`; the proxy got its own entry, a 3 second budget, a failure memo and a prefetch skip; the server client gained `session.signOut`, which always clears the cookies; an unconfirmed sign out everywhere answers `503`.
- **`__Host-` in development**: browsers that developers mostly use treat `localhost` and `*.localhost` as secure contexts and accept `Secure` cookies over plain `http`, so one set of names works in development and production. Keeping one set avoids a switch that could leave production cookies without `Secure`.
