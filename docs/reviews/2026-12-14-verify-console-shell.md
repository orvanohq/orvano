# Verify: the console shell (spec 0074, pull request 2) · 2026-12-14

**Result**: PASS, after two fixes found on the way (below). Run against the contributor AppHost (Postgres 17, `orvano`, the executor, Mailpit) with `Console__RootPath` pointed at this branch's `console/out`, driven in a real Chromium by a throwaway Playwright script. The instance was claimed fresh through `/console/setup/` with a generated test admin, and two projects, `verify-one` and `verify-two`, were made through the console.

## The built console served by `orvano`

- New project, twice, landed on each project's Database page with its `h1`; the project cards link to Database (AC-19).
- At 1440px: Logs showed the sidebar expanded at 240px; the Database link moved focus to the Database `h1`, the sidebar became the 56px rail and the Tables column showed outside `main` (AC-14, AC-18, AC-21).
- On Database the toggle widened the sidebar to 240px and stored `{"panel":"expanded"}` only; a reload on Storage kept 240px and Logs stayed expanded. On the SQL console, Ctrl+B from the page collapsed it, and Ctrl+B inside the Query field left it alone (AC-15, AC-16).
- Overview and Sites were not in the sidebar; `/project/overview/` landed on the project's Database page, and Back went to the page before it (AC-19).
- From the SQL console the switcher searched "two", Enter opened `/project/database/?project=<verify-two>` with only the project, announced "Database" and focused the `h1`; Escape returned focus to the switcher (AC-20).
- Settings: General at `/project/settings/`, then each panel link (Platforms, API keys, Agent tokens, Signing keys, Members, Delete project) opened its own page with its `h1` and `aria-current` on the link (AC-23).
- At 1024px the sidebar was the rail; the toggle opened the Navigation sheet, Escape returned focus to the toggle, and nothing was stored. Widening to 1440px with the sheet open closed it and docked the sidebar expanded (AC-15, AC-16).
- At 390px the sidebar was hidden; the Tables picker opened the panel in a sheet and Escape returned focus to it; the Database header put New table under the title; Settings showed "Settings: API keys"; the drawer's Webhooks link closed it and focused the Webhooks `h1` (AC-14, AC-22, AC-24).
- With reduced motion the sidebar's transition duration was 0 after a toggle (AC-17).

## Fixed during verify

- The switcher highlighted "All projects" while the list loaded and kept it, so typing a name and pressing Enter opened Projects. The highlight now follows the first match whenever the list changes; `switcher.spec.ts` covers it.
- The Delete project page showed an empty bordered box (its only content was the button in the header). The button and a line on what it removes now sit in the box.

## Commands

- `lint`, `typecheck` and `build` pass; the whole Playwright and axe suite passes, with the new `sidebar.spec.ts`, `switcher.spec.ts`, `panels.spec.ts` and `shell-a11y.spec.ts` (axe on the expanded sidebar, the rail with the Tables column, the switcher, the Settings column, the sheet, the drawer and the picker, in light and dark).
