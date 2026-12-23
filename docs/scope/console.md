# Scope: Console

The shell and the shared pages of the dashboard. Each service's own pages live in that service's file and ship with it. The look comes from `docs/design/design-system/` and `docs/design/mockups/`. Part of the [Orvano scope](index.md).

## M0 (Phase 1: Foundation)

### 5. Console shell & design foundation · done
The design system wired into the real console, and the empty app shell served by the host. It closes the M0 thread at the UI end.
**Done when:** the console static export is served at `/console` through Caddy; the tokens from `docs/design/design-system/` are mapped onto the component library's variables; the app shell (service rail, top bar with a project switcher slot and an approvals badge slot, theme toggle) renders in light and dark; base components (button, badge, table, form, side sheet, code block) handle focus and keyboard.
Spec [0003](../specs/0003-console-shell-design-foundation/index.md) · code in `console/`, `server/src/Orvano.Host/ConsoleFiles/`, `server/src/Orvano.AppHost/`, `server/tests/Orvano.IntegrationTests/`, `deploy/orvano.Dockerfile`, `deploy/smoke-test.sh`, `.github/workflows/ci.yml`
- [x] Design it (spec): `/architect console shell & design foundation`
- [x] Build it: `/develop console shell & design foundation`
  - [x] The thread: the host serves the export at `/console` (redirects, not found, missing files, headers, caching), the Node stage in the image, smoke and host tests (AC-1, AC-2, AC-3, AC-4, AC-15)
  - [x] Design foundation: generated tokens and colour check, shadcn mapping, fonts, favicon, theme menu, providers (AC-5, AC-6, AC-7)
  - [x] Shell and routes: rails, top bar, drawer, skip link, page titles, project guard, stubs, not found (AC-8, AC-9, AC-10, AC-11)
  - [x] Base components and the kit page (AC-12)
  - [x] Playwright and axe tests, the console CI job, the AppHost console resource (AC-13, AC-14, AC-15)
- [x] Verify it: `/check verify console shell & design foundation`

## M9 (Phase 3: Launch)

### 103. Console on Vite · done
Move the console from the Next.js static export to a Vite single page app (it needs no server rendering and no SEO), and ship the console UX fixes the owner accepted from the 2026-12-14 research report: a labelled sidebar that folds to the icon rail on panel pages, a project switcher, secondary panels in their own shell column, one tab strip, one time format, shared loading, error and empty states, and the route announcer, focus and scroll handling Next.js gave for free. It runs before features 79, 86, 88 and 89. Alpha overall; the session gate, the CSRF header, `safeNext` and the entry pages (sign in, invite, device, authorize) get the Beta `/test` pass.
**Done when:** `orvano` serves the Vite build at `/console` with every page reachable by address and reload; the dev server proxies the API; the sidebar, switcher, panels and announcer behave as the report recommends; the whole Playwright and axe suite passes on the new shell.
- [x] Design it (spec): `/architect console on vite`
- [x] Build it: `/develop console on vite` · code: `console/src/router/`
  - [x] Pull request 1, the migration: Vite, React Router, per page HTML, host `/assets/`, titles, announcer, focus, scroll, theme, lint, dev proxy, CI (AC-1 to AC-13)
  - [x] Pull request 2, the shell: labelled sidebar and rail, panel column and pickers, Settings pages, project switcher, hidden placeholders (AC-14 to AC-24)
  - [x] Pull request 3, shared patterns: one tab strip, one time format, shared states, page widths and dialog sizes (AC-25 to AC-28)
  - [x] Accessibility across all three (AC-29)
- [x] Verify it: `/check verify console on vite`
- [x] Test it: `/test console on vite` (Alpha, Beta for the session gate, CSRF, `safeNext` and the entry pages)
Spec [0074](../specs/0074-console-on-vite/index.md)

### 86. Project overview page · done
The first page of a project: how it is doing and how to connect to it.
**Done when:** the overview shows requests, errors, users, storage and function runs from per project usage counts; quick start snippets for Flutter, Next.js and TypeScript are there; the projects list shows health and usage as in the `Projects` mockup.
**From spec 0071:** link the error counts to the Logs page with `level=error` (build the link with `filtersQuery` from `console/src/logs/filters.ts`, `range=24h` for a day).
Spec [0084](../specs/0084-project-overview-page/index.md) · code in `server/src/Modules/Orvano.Modules.Usage/`, `console/src/overview/`, `console/src/projects/`
- [x] Design it (spec): `/architect project overview page`
- [x] Build it: `/develop project overview page`
  - [x] The thread: the Usage module, request counts, the flush, `project_usage.get` and the Overview page with Requests and Errors linked to Logs (AC-1, AC-3, AC-4, AC-6, AC-10, AC-11, AC-12, AC-14, AC-21)
  - [x] Function runs, the measure job (users, storage, failing webhooks and domains) and health (AC-2, AC-5, AC-8, AC-15)
  - [x] `project_usage.list` and the Projects page cards (AC-7, AC-19)
  - [x] The chart, quick start snippets and Connect your AI (AC-13, AC-16, AC-17)
  - [x] Retention and cleanup, states, accessibility and docs (AC-9, AC-18, AC-20)
- [x] Verify it: `/check verify project overview page`

### 87. Unified logs page · done
One place to search every log a project produces.
**Done when:** one page searches logs across API, functions and sites, and filters by request id.
**From spec 0065:** build the page over `log.list` (filters `since`, `until`, `service`, `level`, `request_id`, `function`, `q`; cursor paging both ways; `logs.range_too_wide`, `logs.search_too_broad`, `429` and `logs.busy` shown as hints); sites join the stream as a new `service`.
Spec [0071](../specs/0071-unified-logs-page/index.md) · code in `console/src/logs/`, `console/src/app/(console)/project/logs/`
- [x] Design it (spec): `/architect unified logs page`
- [x] Build it: `/develop unified logs page`
  - [x] One follower: the follow loop moved to `src/logs/` with a filter object, the function tab on it (AC-9)
  - [x] Search: the address grammar, the paged search, entries, the filter bar and Load more (AC-1 to AC-5)
  - [x] Hints and the request explain panel (AC-7, AC-8)
  - [x] Live mode, the entry sheet and Open in Logs (AC-5, AC-6, AC-10)
  - [x] Close: roles, accessibility, tests and the docs section (AC-11 to AC-14)
- [x] Verify it: `/check verify unified logs page`
- [x] Test it: `/test unified logs page` (Alpha)

### 88. Command palette · done
`⌘K` to reach any page or action from the keyboard.
**Done when:** the palette opens any page and runs any action the signed in role is allowed to use.
Spec [0088](../specs/0088-command-palette/index.md) · code in `console/src/palette/`, `console/src/shell/`, the owning components of the action catalog
- [x] Design it (spec): `/architect command palette`
- [x] Build it: `/develop command palette`
  - [x] The thread: shortcut, trigger, dialog, Go to pages and the close then move order (AC-1 to AC-4, AC-11)
  - [x] Intents and the first actions, the target step, in place actions (AC-8, AC-12 to AC-14)
  - [x] Resources, projects, the empty query order, counts (AC-5 to AC-7, AC-9, AC-10)
  - [x] The whole catalog with its owners, roles, destructive marks, recents and the leave guard on the router blocker (AC-8, AC-11, AC-15 to AC-17)
  - [x] Accessibility, the Playwright and axe suite, the docs page (AC-18 to AC-20)
- [x] Verify it: `/check verify command palette`
- [x] Test it: `/test command palette` (Alpha)

### 89. Console completeness pass · done
The sweep that makes the dashboard complete: fill the gaps, then hold every page to the design system.
**Done when:** every v1 page in the spec exists, including project settings (platforms, API keys, members, export `orvano.json`, delete project) and instance settings; a Viewer sees a read only console; empty, loading and error states follow the design system; keyboard and contrast checks pass; browser tests cover the main flows.
**From spec 0075:** the export `orvano.json` button is a TypeScript port of `ConfigExport.Build` (`server/src/Orvano.Wire/Config/`) over `@orvano/management`, built after the Vite console (spec 0074) and pinned to the C# builder by the shared fixture `tools/fixtures/config/export/`; it writes the same bytes `orvano pull` writes.
Spec [0098](../specs/0098-console-completeness-pass/index.md) · code in `console/src/project-settings/export/`, `console/src/components/`, `console/tests/completeness.spec.ts`
- [x] Design it (spec): `/architect console completeness pass`
- [x] Build it: `/develop console completeness pass`
  - [x] The thread: the `orvano.json` export, its fixture, palette action and docs (AC-2 to AC-7, AC-19)
  - [x] Shared parts: read only note, Load more, focus, headings in every state, `border-strong` (AC-8, AC-9, AC-11, AC-12, AC-14)
  - [x] Every area on the shared parts: states, copy, focus, announcements (AC-8, AC-10 to AC-13, AC-15)
  - [x] The page walk, the missing flow tests, Firefox and WebKit in CI (AC-1, AC-16 to AC-18)
- [x] Verify it: `/check verify console completeness pass`
- [x] Test it: `/test console completeness pass` (Alpha)

## Deferred
- **Auth console gaps**: Add user, an unverified badge and filter, password resets and magic links from a user's page, bulk delete; by the owner's decision, after the public release (from spec 0098)
- **Orvano Assistant**: a chat panel grounded in the project's schema, logs and docs
- **Self collapsing secondary panel**: the Tables, Buckets and Functions panels fold away on their own (from spec 0074)
- **Cross project approvals on instance pages**: needs an instance level pending count (from spec 0074)
- **Compact filter bars and long forms in sheets**: one 32 px toolbar with chips on Logs and Users; New table, Edit column and Add webhook in a right sheet (from spec 0074)
