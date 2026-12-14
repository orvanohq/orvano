# Verify: console on Vite · spec 0074 · updated 2026-12-14

_Last run: PR1 passed on 2026-12-14 ([report](../../reviews/2026-12-14-verify-console-on-vite.md)); PR2 passed on 2026-12-14 ([report](../../reviews/2026-12-14-verify-console-shell.md)). Steps derived from spec 0074 acceptance criteria. `/check verify` runs these against a real Orvano (the AppHost, and the built console served by `orvano`); `/test` locks the durable ones. Pull request 2 and 3 add their own sections below._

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

## Pull request 2: the shell

### UI / manual (the built console served by `orvano`)

- [x] At 1440px: Logs shows the sidebar expanded at 240px, Database shows the 56px rail with tooltips and the 224px Tables column outside `main`; toggling on Database survives a reload on Storage and leaves Logs expanded (`localStorage["orvano:sidebar"]` holds only the toggled field) → AC-14, AC-16, AC-18, AC-21
- [x] The toggle animates the width over 150ms; a move between Logs and Database does not animate; with reduced motion nothing animates → AC-17
- [x] ⌘B or Ctrl+B toggles from the page, types in the SQL editor and in a search field, and does nothing in an open dialog → AC-15
- [x] At 1024px the sidebar is the rail and the toggle opens the labelled list in a sheet; Escape returns focus to the toggle; nothing is stored; widening to 1280px closes the sheet → AC-15, AC-16
- [x] At 390px the toggle opens the drawer; choosing an item closes it and focuses the new page's heading → AC-14
- [x] Overview and Sites are gone from the sidebar, their addresses land on Database without a history entry, and a project card and New project open Database → AC-19
- [x] The switcher on a table's Schema tab: search, Enter on another project, the Database landing of that project with only `?project=`, the title announced and focus on the `h1`; Escape returns focus; a viewer sees no New project → AC-20
- [x] Below 1024px the Database, Storage, Functions and Settings pages show the picker button (`Table: posts`, `Tables`), which opens the panel in a sheet → AC-22
- [x] Settings has one page per section; a developer who opens `/project/settings/delete/` lands on General → AC-23
- [x] At 390px a table, bucket and function header put the title on its own row with the actions below → AC-24

### Commands

- [x] `pnpm --filter @orvano/console lint`, `typecheck` and `test:e2e` pass, with `sidebar.spec.ts`, `switcher.spec.ts`, `panels.spec.ts` and `shell-a11y.spec.ts` (axe on the expanded sidebar, the rail and panel column, the switcher, the sheet, the drawer and the picker in both themes) → AC-14 to AC-24, AC-29

### Notes

- The panel column is filled by a portal: each area frame renders `SecondaryPanel`, which sends its panel into the shell's column slot from 1024px, so the panel keeps its area's providers (the Database migration flow) while sitting outside `main`. The spec's design sketched a registry in the shell; the portal gives the same landmark and layout without lifting those providers.

## Pull request 3: shared patterns

### UI / manual (the built console served by `orvano`)

- [x] A project card reads "Created just now", the member row "just now"; focusing the joined time in the table opens the ISO tooltip, which matches the `datetime` attribute → AC-26
- [x] At 1920px Logs' container is 1632px wide (`full`) and Members' stops at 1280px (`form`); New project opens at 448px and New table at 768px → AC-28
- [x] Logs' Search and Live are a toggle group: Live becomes `aria-pressed="true"` on `bg-surface`, the address gains `live`, and axe finds nothing → AC-25, AC-29
- [x] At 390px the five Email tabs fit with no More; a function's seven do not: Settings is scrolled into view with `aria-current`, More lists Deployments, Runs, Logs and Triggers, choosing Deployments opens it, scrolls it into view and focuses the page `h1`; axe finds nothing with the menu open in light and dark → AC-25, AC-29
- [x] The Auth tabs mark Security current; the SQL console loads with no stuck loading line; the Audit log's first row reads "just now" and axe finds nothing → AC-25, AC-26, AC-27, AC-29

### Commands

- [x] `pnpm --filter @orvano/console lint`, `typecheck` and `test:e2e` pass (884 tests), with `patterns.spec.ts`: the time format on a fixed clock and its refresh, the tooltip from the keyboard, the tab strip and its More menu at 390px, the Logs toggle, a load error with Try again, the table skeleton's status, a panel's compact error, page and dialog widths, and axe in light and dark; `kit.spec.ts` checks the kit's new States section → AC-25 to AC-29

### Notes

- `cn` from the package read the type scale (`text-small`, `text-body`) as colours, so a size beside `text-ink-muted` was dropped. `src/lib/utils.ts` now sets the merger up with the scale, and lint sends every import there.
- Under a minute a time reads "just now", as the console's sentences use it; a sentence that names an absolute time (the cancel confirm, the webhook off banner) uses `formatDate`, so it never reads "on 3 minutes ago".
- Playwright now runs in `UTC` and `en-US`, so a date reads the same on every machine.

## Acceptance-criteria coverage

- AC-1 build output · AC-2 host · AC-3 client moves and the slash · AC-4 titles · AC-5 announcer · AC-6 focus · AC-7 scroll and history state · AC-8 theme · AC-9 dev server · AC-10 lint and types · AC-11 SDK from source · AC-12 image and CI · AC-13 suites and the Beta areas · AC-14 sidebar state · AC-15 toggle and shortcut · AC-16 memory · AC-17 motion · AC-18 items · AC-19 placeholders · AC-20 switcher · AC-21 panel column · AC-22 picker · AC-23 Settings pages · AC-24 headers · AC-25 tab strip and toggle · AC-26 time format · AC-27 states · AC-28 widths · AC-29 accessibility
