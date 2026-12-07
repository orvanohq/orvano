# 0019. TypeScript SDK core: rationale

The decision record behind [index.md](index.md). `/develop` builds from `index.md`; this file says why.

## Context

Spec 0015 gave the `orvano` npm package generated service classes that describe each call as an `ApiCall` and hand it to a `Transport`, but nothing implements that seam yet: the package cannot talk to a server. Spec 0016 fixed how sessions work on the wire (a 15 minute access token, a refresh token that rotates on each use, a 10 second grace for a refresh sent twice, sign out that works at once) and left the client half to the SDK cores: keep both tokens, refresh on expiry, sign out locally when the session ends, persist a new refresh token before using it. Spec 0018 added the first sign in method and links that return to the app with a token in the address. Spec 0006 fixed retries on the server side (idempotency keys, `Retry-After`, problem answers with stable codes).

The design spec sets hard limits: one package for browsers, React Native, Node, Bun and Deno, ESM, nothing beyond `fetch` and `WebSocket`, `orvano/server` throwing in browsers, and `orvano/next` living in the same package later. Each runtime differs in what it offers: React Native lacks parts of `crypto` and `AbortSignal`, Deno and recent Node have a `localStorage` that persists to disk in surprising places, browsers block headers a CORS preflight does not allow, and only browsers have `navigator.locks` and the `storage` event.

The console is the first real user. It still calls most endpoints through a hand typed `apiFetch` with hand written types that spec 0010 promised to throw away at this feature, and its cookie session needs a CSRF header that no app client ever sends.

Getting this wrong is costly in quiet ways: a refresh token lost between two tabs signs users out at random, a retry with a new idempotency key charges twice, a server key compiled into a web bundle leaks every project, and an SDK that hides the stable error `code` makes coding agents parse English. Not deciding leaves every app and the console writing its own transport, which is exactly what the contract first design exists to prevent.

## Options considered

### Option 1: one `fetch` transport with a pluggable credential (chosen)

A single hand written `createTransport` does everything HTTP: URL, headers, idempotency keys, retries, timeouts, and problem errors. Who the caller is lives in a small `Credential` object (headers, a recover hook for `401`, an observe hook for answers). `createClient` plugs in a session credential, `createAdminClient` a key credential, the console a cookie and CSRF credential, and `orvano/next` later a cookie reading one. The client object is the generated services plus `session`, `handleEmailLink` and `dispose`.

**Pros**:
- One code path for every caller, so a retry or error fix lands everywhere, the console included.
- New sign in methods and new services need no SDK change: tokens are recognized by shape and services come from the generator.
- Feature 25 gets a ready seam instead of a fork of the transport.

**Cons**:
- The credential hooks are a second internal contract to keep stable.
- Shape detection is implicit; an endpoint that answers tokens signs the client in whether or not its author meant it.

### Option 2: a hand written `AuthClient` that wraps each sign in method

The transport stays dumb; a hand written class wraps the generated `AuthService`, and each sign in method is overridden to store the session, as Supabase and Appwrite do in their own SDKs.

**Pros**:
- Explicit: reading the class shows exactly which methods sign in.
- Room for per method extras (for example PKCE state for OAuth).

**Cons**:
- Every new sign in method (features 23 and 24 are already coming) needs a hand written override, and a generated method nobody wrapped answers tokens that are silently not stored.
- The wrapper duplicates generated signatures and doc comments, which drift.

### Option 3: an existing HTTP client library (`ky`, `ofetch` or `axios`) for retries and hooks

Use a small fetch wrapper for retries, timeouts and hooks, and write only the session logic.

**Pros**:
- Less retry and timeout code to write and test.
- Battle tested edge cases (body re-reads, header merging).

**Cons**:
- Breaks the design spec's "nothing beyond `fetch`" and adds a runtime dependency every app downloads.
- None of them know idempotency keys, `Orvano-Project`, problem codes or refresh single flight, so the hard parts are still ours.

### Option 4: stateless clients, the app keeps tokens

`createClient` takes an access token (or a getter) and nothing else; the app stores, refreshes and rotates tokens itself.

**Pros**:
- Smallest SDK, no storage choices, works the same everywhere.
- No hidden state.

**Cons**:
- Every app reimplements refresh, single flight and persist before use, which spec 0016 shows are subtle (a lost answer after the grace ends the session).
- Contradicts the scope row: the package "signs in, keeps and refreshes a session".

## Rationale

The scope row asks for a package that signs in, keeps and refreshes a session and retries safely with only `fetch`, which rules out Option 3's dependency and Option 4's stateless shape. Between Options 1 and 2 the deciding force is the generator: Orvano's promise is that an endpoint plus two commands yields SDK methods with nothing written twice. Option 2 breaks that promise for exactly the methods that matter most, and the failure mode (tokens answered but not stored) is silent. Shape detection turns the sign in rule into one invariant that spec 0016's token body already guarantees, and the unit test on named operation IDs catches the few places the core does depend on names.

The credential seam is what lets the console, apps, servers and later Next.js share one transport without the public package learning about console cookies or Next.js internals. Its cost, one more internal contract, is small next to four transports drifting apart. The retry policy follows the engineer's pick and spec 0006's guarantees: a change with a key cannot apply twice, so retrying it is safe; the 10 second cap on `Retry-After` keeps an app from hanging on a rate limit window it should show to the user. Refresh behaviour follows spec 0016's handoff, with two additions argued below.

### Calls made while writing

- **Refresh on `auth.token_invalid`**: spec 0016 says refresh on `token_expired`. But revoking a signing key (spec 0016's rotate with `revoke_previous`) turns every live access token into `token_invalid` while their sessions and refresh tokens stay good. Signing those users out would be wrong; one refresh fixes them, and a refresh token that is really bad still signs out through `refresh_token_invalid`. The cost is at most one extra refresh per bad token, once per call.
- **8 second refresh budget**: spec 0016 warns that a refresh answer lost and retried after the 10 second grace ends the session. The whole refresh, every attempt and wait, fits in 8 seconds of its first attempt, leaving 2 seconds for transit. After that the SDK keeps the session and the next call tries again with the stored token. That works when the lost refresh never committed. When it did commit and its answer was lost, a later retry past the grace answers `auth.refresh_token_reused` and the session ends: the user signs in again. This is the server's theft rule working as designed, and the SDK cannot avoid it without the lost answer.
- **`expires_in` over the timestamp**: phones and test machines run with wrong clocks; a relative lifetime measured on the device needs no skew handling.
- **Web Locks plus a storage re-read**: two tabs refreshing at once both succeed thanks to the grace, but each rotation burns a server round trip and writes; the lock makes the second tab adopt the first one's result. Runtimes without locks still work through the grace.
- **`credentials: "omit"`**: the console's cookie stage runs before the user token stage (spec 0016), so a same site app sending cookies would act as the console admin. Omitting cookies removes that whole class of confusion.
- **Shape over operation lists for sign in**: the five operation IDs the core still names (refresh, two sign outs, session read, verify) have no shape to recognize them by; a unit test pins them.
- **`tsc` over a bundler, with `publishConfig.exports`**: the workspace keeps importing `.ts` sources (spec 0015's working setup for the console and `node --test`), while the published package gets compiled ESM and types. pnpm rewrites `exports` from `publishConfig` at pack time, so there is one `package.json` and no build step in development.
- **Errors**: one family with `instanceof` checks, the stable `code` and a type guard is what coding agents handle best; `sdk.` codes mark SDK made failures without clashing with the server catalog.
- **ESLint rules for isomorphism**: the promise "browser, React Native, Node, Bun and Deno" is easy to break with one `Buffer` or `process.env`; a lint rule makes it a build failure.
- **Integration harness**: the engineer picked "from the .NET tests" in this conversation. Feature 22's session had, the same day and with the same engineer, settled a shared `tools/Orvano.SdkTestServer` for every SDK (a shared note records it). Both start the real host with Testcontainers from .NET; one harness for all SDKs is strictly better than two, so this spec uses the shared tool and records the change openly here and under *Decision*.

### Changes from the cross check

A read only pass on another model (Fable 5.2) raised 18 items; every recommended fix was applied:

- `orvano/server` export conditions list `workerd`, `edge-light`, `worker`, `deno`, `bun` and `node` before `browser` and `react-native`, so edge runtimes load the real module; jsdom counts as a browser (AC-14).
- Every refresh re-reads the store and adopts another client's newer session; a sign out code clears only when the store holds no other session (AC-10, AC-11), so a stale client cannot wipe a shared session where Web Locks do not exist.
- The credential's `headers(call)` runs for every call, so the console sends `Orvano-Csrf` on anonymous changes (claim, sign in, invitation accept) as `apiFetch` does; the console wraps `Transport.request` for its `401` and `403` handlers and has no `recover` (AC-15, AC-18).
- `url: "/"` stays relative and resolves at request time, so a module scope transport survives the Next.js static prerender (AC-1).
- A generation counter drops refresh results that finished after a sign out, `clear()`, a new sign in or a `storage` event (AC-10).
- Docs and the security model warn against a module scope user client on a server.
- `handleEmailLink` keeps its promise per address, keeps the router's history state, answers `null` with no address, and `action: null` for a link with none (AC-13).
- Store failures keep the session in memory and never fail a call whose tokens were issued (AC-8, AC-9, AC-11).
- The refresh budget covers every attempt (each attempt's timeout is cut), the Web Lock wait is capped at 8 seconds, and the rationale now says plainly that a committed refresh whose answer was lost past the grace ends the session.
- The integration suite names its proactive refresh mechanism, fails rather than skips under `CI`, and runs as a step in spec 0020's job with named path inputs; SMTP provisioning is a follow up on spec 0020 (AC-19).
- The console keeps `retries: 0`; `secretResponse` calls are not retried after a lost answer, so a sign in is never turned into `idempotency.response_unavailable` (AC-4, AC-18).
- Public types avoid DOM only types; `test:dist` type checks without the `DOM` lib; the samples tsconfig change is named (AC-15, AC-16).
- `storage` events map to events by a stated rule; "newer" means a different refresh token (AC-10, AC-12).
- Problem field defaults, `Retry-After` dates, class names and a caller aborting while a shared refresh runs are defined (AC-4, AC-6, AC-10).
- The `304` cache is dropped: the SDK never sends `If-None-Match` (AC-7).
- `dist/` is ignored by Git, Prettier and ESLint; `test:dist` checks the packed manifest; `tsconfig.build.json` has no Node types; feature 40 must publish with pnpm.
- `SessionStorage` is renamed `SessionStore`; the client gains `dispose()`; a failed early refresh still sends the call while the access token is valid.
