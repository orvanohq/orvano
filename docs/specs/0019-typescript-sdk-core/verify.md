# Verify: TypeScript SDK core · spec 0019 · updated 2026-12-06

_Steps derived from spec 0019 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones. The SDK has no screen of its own: its steps run as unit tests on a fake `fetch`, as the integration suite against a real Orvano, and as the console and docs site, which both run on it._

Set up once: `pnpm install`, then for the integration steps start the shared SDK test server (`dotnet run --project tools/Orvano.SdkTestServer`, spec 0020) and wait for `.sdk-test-server.json` (or pass `--out` and set `ORVANO_TEST_SERVER`). For the console steps build it first (`pnpm --filter @orvano/console build`).

## Commands

- [x] `pnpm --filter orvano test` → every core test passes (`test/core/transport.test.ts`, `session.test.ts`, `browser.test.ts`, `admin.test.ts`), with no server → AC-1 to AC-15, AC-19
- [x] `createClient` with a bad `url` (`orvano.test`, `ftp://…`, a query, user info), `project`, `retries` (11, 1.5), `timeout` (−1, 600001), `storage` or `fetch` → `TypeError` naming the option; a good one sends nothing; `url: "/"` is accepted outside a page and only a request throws; no generated group is named `session`, `handleEmailLink` or `dispose` → AC-1
- [x] A call goes to `url` plus `path` (trailing `/` dropped, prefix kept) with only non null query values, `Accept`, `Content-Type` with a body, `Orvano-Project` from the call or the client only for `required` and `optional` scopes (`required` with none throws first), and `credentials: "omit"` in a browser page → AC-2
- [x] An idempotent call sends one fresh UUID key reused on every retry and on the resend after a refresh, or the caller's key; a dry run sends `Orvano-Dry-Run: true` and no key → AC-3
- [x] Retries after no answer, a timeout, `429`, `502`, `503`, `504`, `409` `idempotency.in_progress` for safe calls only; a secret answer call only after `429`, `503`, `409`; `Retry-After` in seconds or as a date, over 10 seconds thrown at once; backoff with jitter; `retries: 0` off → AC-4
- [x] A hung attempt ends after `timeout` as `OrvanoNetworkError` with `timedOut: true`; a caller's abort rejects with its own reason, unwrapped, during a request, a wait or a shared refresh → AC-5, AC-10
- [x] Problems become `OrvanoApiError` with every field and its defaults; a non problem answer, a `304` and a `2xx` that is not JSON are `sdk.unexpected_response`; `isOrvanoError` narrows by class and code → AC-6
- [x] A repeated read sends no `If-None-Match` → AC-7
- [x] A token answer is stored before the call resolves and emits `signed_in`; a dry run stores nothing; a failing store keeps the session in memory; a failing read counts as no session → AC-8, AC-12
- [x] `session.get`, `getAccessToken`, `onChange` (with a remover), `updated` after `auth.get_session` and `auth.verify_email`, a throwing listener not stopping the others → AC-9
- [x] Early refresh under 60 seconds, reactive refresh on `auth.token_expired` and `auth.token_invalid` once, one shared refresh, adopting a fresher stored session, the Web Lock `orvano.refresh.<project>`, the 8 second budget, a refresh dropped after `clear()` → AC-10
- [x] Sign out on a refresh `401` (`refresh_token_invalid`, `refresh_token_reused`, `session_ended`) and on a call's `session_ended`, adopting another client's session first; `endSession` and `endSessions` clear; a failed sign out keeps the session; `clear()` sends nothing → AC-11
- [x] In a browser page the default store is `localStorage`; `storage` events map to `refreshed`, `updated`, `signed_in` and `signed_out` (`other_tab`); a bad stored value is removed; `dispose` stops both kinds of listener → AC-12
- [x] `handleEmailLink` on the page's own address cleans it with `history.replaceState(history.state, …)` before it posts, shares one promise per address, verifies `verify_email`, answers the token of `reset_password` and of an action it does not post, and throws a failed verification → AC-13
- [x] `createAdminClient` sends the key only on authenticated calls, keeps no session, throws `OrvanoError` in a browser page and in React Native; importing `src/server-browser.ts` throws → AC-14
- [x] `createTransport` with a credential: headers per call (an `undefined` value left out), `recover` once on a `401`, `observe` on `2xx` bodies that are not dry runs; a bad `credentials` mode throws → AC-15
- [x] `pnpm --filter orvano build && pnpm --filter orvano test:dist` → the packed `package.json` exports `dist/` with the server runtimes before `browser` and `react-native` (which point at the throwing module), every named file exists, `dist/index.js` and `dist/server.js` load in Node, and a consumer type checks with Node types and no `DOM` lib → AC-14, AC-16
- [x] `pnpm lint` → both SDK packages pass typescript-eslint's strict type checked rules; a `node:` import, `process`, `Buffer`, `require`, `__dirname` or `console` in `sdks/ts/orvano/src` fails → AC-17
- [x] `pnpm --filter @orvano/console typecheck && pnpm --filter @orvano/console lint && pnpm --filter @orvano/console build && pnpm --filter @orvano/console test:e2e` → every Playwright and axe test passes, light and dark; `grep -rn "apiFetch\|lib/api/types\|ApiProblem\|ApiUnreachable" console/` finds nothing; a change carries `Orvano-Csrf`, a `401` leads to sign in, a `403` `auth.role_required` reads the session again → AC-18
- [x] With the test server up, `pnpm --filter orvano test:integration` → sign up, sign in, the session read, a proactive refresh, two clients refreshing at once, sign out, a server key ending sessions (`session_ended` locally), a typed problem, an idempotent replay, a dry run storing nothing, the Mailpit verification link through `handleEmailLink`, and the admin client all pass; without the file it skips with a reason, and with `CI` set it fails → AC-19
- [x] `pnpm --filter @orvano/website lint && pnpm --filter @orvano/website typecheck && pnpm --filter @orvano/website build && pnpm --filter @orvano/website test:e2e` → `/docs/sdks/typescript/` builds in an SDKs group after API, passes axe in both themes, and `sdk-client.ts`, `sdk-admin.ts`, `password-sign-in.ts` and `server-sign-in.ts` compile against the real package → AC-20
- [x] The design spec and specs 0010, 0015, 0016 and 0018 each carry the spec 0019 amendment; the `sdks/ts/orvano` README shows the quick start → AC-20

## Value sourcing

- [x] The access token's local expiry is `Date.now()` plus the answer's `expires_in` seconds, never `access_token_expires_at` → the token answer (spec 0016)
- [x] The refresh window (60 seconds), the refresh budget (8 seconds, inside the 10 second reuse grace) and the `Retry-After` cap (10 seconds) are constants in `session.ts` and `create-transport.ts` → spec 0019, AC-4 and AC-10
- [x] Whether an answer is a session is its shape (both tokens, `expires_in`, `session.id`, `user.id`), not its operation → spec 0019, AC-8
- [x] The store key is `orvano.session.<project>` and the lock name `orvano.refresh.<project>` → the client's `project` option

## Notes from the build

- The spec's file table names `storage.ts`; the build calls it `store.ts`, and puts `createClient` and `createAdminClient` in `core/create-client.ts` and `core/create-admin-client.ts` (exported from `src/index.ts` and `src/server.ts`). Behaviour is as specified.
- `Credential.headers` may answer `undefined` for a header, which is left out, so a credential can be written as one conditional expression.
- The console's transport keeps the SDK's default 30 second attempt timeout (`apiFetch` had none); a timed out call shows as unreachable.
- The CI step for the integration suite goes into spec 0020's integration job, which lands with feature 22: whichever of features 21 and 22 merges second adds the other's step (shared note `sdk-test-server.md`).
- The samples `sdk-admin.ts` and `server-sign-in.ts` sign up a fresh `ada+<uuid>@example.com` each run, so they can run one after the other against one project.

## Verify results · 2026-12-06

Every step above passed. Evidence: `pnpm --filter orvano test` 84 of 84; `test:dist` passed; `pnpm lint` passed, and a probe file using `node:fs`, `process`, `Buffer` and `console` in `src/` failed with four errors; the integration suite passed 10 of 10 four times against the shared SDK test server, skipped all 10 with a reason without the file and failed with `CI` set; all four samples ran against a real Orvano; the console built and passed 262 Playwright tests (38 axe, light and dark) with no `apiFetch` left; the docs site passed 60 tests, the new page passing axe in both themes. In the live console on the AppHost, a change sent `Orvano-Csrf`, `Idempotency-Key` and same origin credentials, a read sent only `Accept`, sign in led back to `next`, a signed out load led to sign in after one session read, and a `429` showed "Can't reach Orvano".

Found, not caused by this feature: when the session ends on another device while a console page is open, the next navigation reads `GET /v1/account/session` in a loop (about 110 times in 4 seconds, then `429`) instead of leading to sign in. `main` before this branch does the same (119 reads in 4 seconds), so it is a follow up for the session gate (a second observer of the errored session query, the gotcha `console/AGENTS.md` names for the invite page), not a blocker for feature 21.
