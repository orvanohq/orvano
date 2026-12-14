# Verify: console on Vite · spec 0074 · updated 2026-12-14

_Last run: PR1 passed on 2026-12-14 ([report](../../reviews/2026-12-14-verify-console-on-vite.md)). Steps derived from spec 0074 acceptance criteria. `/check verify` runs these against a real Orvano (the AppHost, and the built console served by `orvano`); `/test` locks the durable ones. Pull request 2 and 3 add their own sections below._

## Pull request 1: the migration

### UI / manual (the built console served by `orvano`)

- [x] Build the console (`pnpm --filter @orvano/console build`), point `Console__RootPath` at `console/out`, sign in at `/console/` → the Projects page, title "Projects · Orvano" before any script runs (view source) → AC-1, AC-4
- [x] Reload `/console/project/logs/?project=…` and `/console/project/database/?project=…` → each renders with its own title → AC-2, AC-4
- [x] Open `/console/project/logs/x` → `404`, the not found page in the console frame with no rail, title "Page not found · Orvano" → AC-2
- [x] Click through Database, Storage, Functions, Logs and Settings in the rail, then Projects → no document reload (a marker on `window` survives), no `4xx` in the network panel, every address starts with `/console/` → AC-3
- [x] With a screen reader (or the `#route-announcer` region in the inspector), click a rail link → the new title is announced and focus is on the page's `h1`; change a Logs filter → nothing is announced and focus stays → AC-5, AC-6
- [x] Scroll down a long page (the kit page), leave it, go Back → it returns at the same scroll position; a rail click lands at the top → AC-7
- [x] On the invite or reset password page with a `#token`, the token leaves the address and Back still works → AC-7
- [x] OS in dark mode, choose Light, reload → light from the first paint, no React warning about a script tag in the browser console → AC-8
- [x] Response headers: `/console/assets/*.js` has `Cache-Control: public, max-age=31536000, immutable`; HTML and `/console/icon.svg` have `no-cache` → AC-2

### UI / manual (the dev loop)

- [x] `dotnet run --project server/src/Orvano.AppHost` → open the console link (`/console/` on the Vite port), sign in, rename a project (the `PATCH` carries `Orvano-Csrf`), open Realtime and see the socket connect through the proxy → AC-9
- [x] Edit a console file and an SDK source file → the dev server reloads with the change → AC-9, AC-11
- [x] Open the dev server at `/console` without the slash → `308` to `/console/` → AC-9

### Commands

- [x] `pnpm --filter @orvano/console lint` and `typecheck` pass; adding `import Link from "next/link"` or a `react-router` import outside `src/router/` fails lint → AC-10
- [x] `grep -rn "from \"next\|next-themes" console/src console/tests` finds nothing; `console/src/app`, `next.config.ts` and `next-env.d.ts` are gone → AC-1
- [x] `pnpm --filter @orvano/console test:e2e` passes (the whole suite, with `navigation.spec.ts`, `router-parity.spec.ts` and `serve-export.spec.ts`) → AC-13
- [x] `dotnet test --project server/tests/Orvano.IntegrationTests -- --filter-class "*ConsoleFilesTests"` passes → AC-2
- [ ] (left to CI on the pull request) `docker build -f deploy/orvano.Dockerfile .` builds, and `deploy/smoke-test.sh` passes its console steps (`/console/project/logs/` title, an immutable `/console/assets/` script) → AC-2, AC-12

## Acceptance-criteria coverage

- AC-1 build output · AC-2 host · AC-3 client moves and the slash · AC-4 titles · AC-5 announcer · AC-6 focus · AC-7 scroll and history state · AC-8 theme · AC-9 dev server · AC-10 lint and types · AC-11 SDK from source · AC-12 image and CI · AC-13 suites and the Beta areas
