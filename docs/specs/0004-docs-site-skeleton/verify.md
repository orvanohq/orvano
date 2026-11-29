# Verify: Docs site skeleton · spec 0004 · updated 2026-11-28
_Steps derived from spec 0004 acceptance criteria and its Value sourcing table. `/check verify` runs these; `/test` locks the durable ones._

## UI / manual

Build the site (`pnpm --filter @orvano/website build`), then serve it with `pnpm --filter @orvano/website preview --port 3200` and open `http://localhost:3200/`.

- [ ] Open `/` → the browser lands on `/docs/` → AC-1
- [ ] On `/docs/` → a plain page (no hero) with one paragraph on what Orvano is, the note "Orvano is pre alpha. These docs grow with each release.", and a "Start here" list linking to Check your server and the GitHub repo → AC-6
- [ ] The sidebar → one group, "Start here", holding "Overview" and "Check your server"; the current item is tinted `brand-subtle` with `brand-ink` text → AC-3, AC-6
- [ ] The top bar → a 10px `brand` square with small rounded corners and "Orvano" in `ink`, weight 600; clicking it opens `/docs/` → AC-3
- [ ] Open `/docs/start/check-your-server/` → it explains `/healthz` and `/readyz`, shows the `curl` line and `{ "status": "ok" }` inline, and a block titled `check-health.ts` whose text equals `website/samples/typescript/check-health.ts` → AC-7
- [ ] Code blocks, the title tab and the terminal frame → `surface-subtle` background, a `border` hairline (including the line under the tab and the terminal bar), rounded corners, no shadow, readable syntax colours in both themes → AC-11
- [ ] Theme switch → offers Dark, Light and Auto. Auto follows the OS; Light overrides an OS in dark mode and Dark overrides an OS in light mode; a reload keeps the choice → AC-4
- [ ] Turn JavaScript off with the OS in dark mode → the site is dark → AC-4
- [ ] Turn JavaScript off with the OS in light mode → the site should be light. **Known gap:** it stays dark, because Starlight writes `data-theme="dark"` into the HTML. Owed to `/architect`; the e2e case is parked with `test.fixme` → AC-4
- [ ] DevTools Network on both pages → no request leaves `localhost:3200`; IBM Plex Sans and Mono load from `/_astro/` → AC-5
- [ ] Tab through `/docs/start/check-your-server/` → the site title, the theme select and the first sidebar link each show a 2px `brand` ring, not clipped by the sidebar pane → AC-12
- [ ] The search button shows "Search" with no "Ctrl K" hint, and Ctrl K (or ⌘K) still opens search → AC-12

## Commands

- [ ] `pnpm --filter @orvano/website build` → writes `website/dist`, prints no warning about a missing `site`; `dist/docs/index.html` and `dist/docs/start/check-your-server/index.html` exist → AC-1
- [ ] `cat website/dist/sitemap-0.xml` → lists `https://orvano.dev/docs/` and `https://orvano.dev/docs/start/check-your-server/` → AC-1
- [ ] Change one character in `website/src/styles/tokens.css`, run `pnpm --filter @orvano/website lint` → fails with the command to run; `pnpm --filter @orvano/website tokens` restores it → AC-2
- [ ] Add `color: #123456;` to `website/src/styles/theme.css`, run `lint` → fails naming the file and line → AC-2
- [ ] Add a type error to `website/samples/typescript/check-health.ts`, run `pnpm --filter @orvano/website typecheck` → exits non zero → AC-8
- [ ] Point the page's `<Sample>` at `typescript/gone.ts`, run `build` → fails with `Sample "typescript/gone.ts" not found in website/samples/` → AC-9
- [ ] Add `samples/typescript/notes.txt` and point `<Sample>` at it, run `build` → fails with `has no known language` → AC-9
- [ ] Add a `ts` fence, a fence with no language, and a direct `<Code>` to a page, run `lint` → each fails with `file:line` → AC-10
- [ ] Add an unshown file under `website/samples/typescript/`, run `lint` → fails naming it → AC-10
- [ ] `pnpm --filter @orvano/website test` → 17 pass, 0 fail → AC-14
- [ ] `pnpm --filter @orvano/website test:e2e` (after a build) → 24 pass, 1 skipped (the parked JS off light case) → AC-3, AC-4, AC-5, AC-6, AC-7, AC-11, AC-12
- [ ] On a pushed branch, CI → the `web` job runs lint, typecheck, Test and build; the `docs-e2e` job runs the Playwright and axe tests → AC-8, AC-13

## Value sourcing

- [ ] Site origin and `/docs/` prefix → `site` in `website/astro.config.mjs` is `https://orvano.dev`; the canonical link on `/docs/` is `https://orvano.dev/docs/`
- [ ] Root redirect target → `dist/index.html` refreshes to `/docs/`
- [ ] Token values → change `bg` in `docs/design/design-system/tokens.json`, run `tokens` and `build` → the page background follows, and the e2e colour checks follow without edits (revert afterwards)
- [ ] Theme mapping → in DevTools, `--sl-color-bg` resolves to `var(--bg)`, `--sl-color-accent` to `var(--brand)`
- [ ] Light or dark → `data-theme` on `<html>` matches the theme select (or the OS on Auto)
- [ ] Fonts → computed `font-family` on body text starts with `"IBM Plex Sans"`, and on code with `"IBM Plex Mono"`
- [ ] Syntax colours → the code block HTML carries the `github-dark` and `github-light` themes
- [ ] Block background → change `surface-subtle` in `tokens.json`, rebuild → the editor, title tab and terminal frame follow (revert afterwards)
- [ ] `<Sample>` code text, language and title → the block's text is the file, `data-language="ts"`, title `check-health.ts`; pass `title="other"` and the title changes
- [ ] Sample server address → `node website/samples/typescript/check-health.ts` with no `ORVANO_URL` prints the "Set ORVANO_URL" message and exits 1; with `ORVANO_URL` pointed at a running server it prints `Orvano is up: ok`
- [ ] Health and readiness bodies → the page shows `{ "status": "ok" }` and `{ "status": "unavailable" }` for `503`, as spec 0002 defines
- [ ] Example address → the pages use `https://orvano.example.com` only
- [ ] Header mark and title → the mark is a `brand` span (no image), the title text is `Orvano`, linking to `/docs/`
- [ ] Favicon → `website/public/favicon.svg` is identical to `console/src/app/icon.svg`
- [ ] GitHub link → the header links to `https://github.com/orvanohq/orvano`
- [ ] Inline language list → the list in `scripts/check-samples.mjs` matches the spec's ten languages
- [ ] Test tool versions → `@playwright/test` and `@axe-core/playwright` in `website/package.json` equal the console's pins
- [ ] Port 3200 → `playwright.config.ts` serves on 3200

## Acceptance-criteria coverage

- AC-1: build, sitemap and redirect steps · AC-2: tokens and raw colour steps · AC-3: sidebar, top bar and e2e · AC-4: theme switch and JS off steps (light OS with JS off is a known gap) · AC-5: network step · AC-6: home and sidebar steps · AC-7: sample page step · AC-8: type error and CI steps · AC-9: missing file and unknown extension builds · AC-10: fence, `<Code>` and unshown sample lint steps · AC-11: code block step · AC-12: focus ring and search button steps, e2e axe scan · AC-13: CI step · AC-14: `test` step
