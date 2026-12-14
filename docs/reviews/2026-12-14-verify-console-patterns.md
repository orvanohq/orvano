# Verify: shared console patterns (spec 0074, pull request 3) · 2026-12-14

**Result**: PASS, after three fixes found on the way (below). Run against the contributor AppHost (Postgres 17, `orvano`, the executor, Mailpit) with `Console__RootPath` pointed at this branch's `console/out`, driven in a real Chromium by a throwaway Playwright script in `UTC` and `en-US`. The instance was claimed fresh through `/console/setup/` with a generated test admin; one project, `verify-patterns`, and one function, `hello`, were made through the console.

## The built console served by `orvano`

- The project card read "Created just now" and the admin's member row "just now" twice. Focusing the joined time inside the table opened the ISO tooltip, the same value as its `datetime` attribute; axe found nothing (AC-26, AC-29).
- At 1920px Logs' container was 1632px wide (`Page width="full"`) and Members' 1280px (`form`). New project opened at 448px (`md`), New table at 768px (`xl`) (AC-28).
- Logs: Search was pressed; Live became `aria-pressed="true"` on the surface fill, never the brand fill, and the address gained `live`; axe found nothing (AC-25, AC-29).
- At 390px the five Email tabs fit, so no More button. A function's seven did not: on its Settings tab, Settings was scrolled into view and marked `aria-current="page"`, More listed Deployments, Runs, Logs and Triggers, and choosing Deployments opened it, scrolled it into view and put focus on the page's `h1`. Axe found nothing with the menu open, in light and in dark (AC-25, AC-29).
- The Auth tab strip marked Security current; the SQL console showed its Query editor with no loading line left behind; the Audit log's first row read "just now", and axe found nothing (AC-25 to AC-27, AC-29).

## Fixed during verify

- The tab strip scrolled the current tab into view before the More button took its place, so on a phone the current tab sat just past the edge. It now scrolls again whenever the strip's width changes.
- The More menu was modal, which hid the rest of the page from assistive technology while the skip link stayed focusable (axe `aria-hidden-focus`). It is now a non modal menu.
- `cn` dropped a type scale size (`text-small`) beside a colour such as `text-ink-muted`, because the merger did not know the console's sizes. `src/lib/utils.ts` now configures it, and lint refuses `cn` from the package.

## Commands

- `lint`, `typecheck` and `build` pass; the whole Playwright and axe suite passes (884 tests) with the new `patterns.spec.ts`.
