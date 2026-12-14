# Verify: console on Vite (spec 0074, pull request 1) · 2026-12-14

**Result**: PASS. Run against the contributor AppHost (Postgres 17, `orvano`, the executor, Mailpit, the Vite dev server proxying `/v1`), with `Console__RootPath` pointed at this branch's `console/out`, driven in a real Chromium. The instance was claimed fresh with a generated test admin, and a project `verify-vite` was made through the console.

## The built console served by `orvano`

- `/console/` answered `200` with "Projects · Orvano" in the HTML; `/console/project/logs/?project=…` with "Logs · Orvano"; `/console/project/logs/x` answered `404` with "Page not found · Orvano". A script under `/console/assets/` had `Cache-Control: public, max-age=31536000, immutable`; `/console/icon.svg` had `no-cache` (AC-1, AC-2, AC-4).
- A deep link to Logs with a made up project sent the signed out browser to sign in with `next` kept. After sign in the guard sent the unknown project to Projects, title "Projects · Orvano", focus on its `h1` (AC-3, AC-6, the Beta session gate).
- New project went to its Overview, announced "Overview", focus on the `h1`; the `POST` carried the CSRF header (the server refuses one without it).
- Clicking Database, Storage, Functions, Logs, Realtime, Webhooks, Email, Settings and Auth in the rail: every title, announcement and `h1` focus was right ("Auth users" for Auth), a marker on `window` survived, and the only `4xx` were the expected ones from before sign in (AC-3, AC-5, AC-6).
- Choosing "Errors only" on Logs wrote `level=error` to the address, announced nothing, and focus stayed on the control (AC-5, AC-6).
- On the kit page, scrolled to 900, Orvano link to Projects landed at the top; Back restored 900 (AC-7). The first try restored 539 once; three more tries restored 900 each time, so this is noted but not reproduced.
- Rename in Settings sent a `PATCH` that answered `200` (CSRF header present).
- OS dark with no choice saved: dark on load. Light saved, reload: light from the first paint; the theme script is the first script in `head`; no React warning in the console (AC-8).
- Entry pages signed in: `/console/device/` "Approve a CLI sign in", `/console/invite/` "Join" with "This invite link isn't valid", `/console/forgot-password/`, `/console/authorize/#error=access_denied` "This sign in cannot go on". `sign-in/?next=//evil.example/` went to Projects (not off site); `sign-in/?next=/console/audit-log/?range=7d` went to that exact address (Beta `safeNext`).

## The dev loop

- Through the Vite port: signed in, the Realtime page loaded, Start on Live events sent `POST /v1/realtime/inspector` (`200`) and its reads through the proxy. A WebSocket to `/v1/realtime` with `orvano.v1` opened through the proxy and got `ready` (AC-9).
- SDK modules load from `sdks/ts/*/src` through `/@fs/`. Appending a line to `src/realtime/realtime-page.tsx` and to an SDK service file each gave `[vite] hot updated` (AC-9, AC-11).
- `/console?x=1` on the dev server answers `308` to `/console/?x=1` (checked earlier with curl).

## Commands

- `lint`, `typecheck` and `build` pass; the whole Playwright and axe suite passed (842); `ConsoleFilesTests` passed (26).
- Not run locally: the image build and `deploy/smoke-test.sh`. CI runs both on the pull request.
