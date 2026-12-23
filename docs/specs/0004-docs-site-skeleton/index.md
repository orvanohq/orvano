# 0004. Docs site skeleton: tokens theme, compiled samples and the /docs URL layout

**Date**: 2026-11-27
**Status**: Accepted

> Amended 2026-12-05 (CI path filters, no spec): the `docs-e2e` job runs on every push to main and on every pull request that changes `website`, `contract`, `docs/design/design-system`, the root workspace files or the CI itself. A pull request that changes none of them skips it, and a skipped job counts as passed. `.github/scripts/ci-changes.sh` holds the path lists. AC-13 reads with this in mind.

> Amended 2026-12-22 by [spec 0100](../0100-landing-page/index.md): `/` is the landing page, no longer a redirect to `/docs/`. AC-1's `dist/index.html` line and its test read with this in mind; `/docs/` and everything below it is unchanged.

## Summary

This spec designs the thin docs site that every later feature adds its page to. Docs pages live under `/docs/` so the address of a page never moves, and the site takes its colours and fonts from the design tokens (the named colours, sizes and fonts in `docs/design/design-system/`). Program code on a page is never typed into the page: it lives in a real file under `website/samples/`, CI type checks that file, and the page shows the file itself. For building, this means a small `<Sample>` component and a site title component, three small check scripts with their tests, a theme file, two pages, and a Playwright and axe scan (an automated accessibility check) in its own CI job.

## Requirements

**User stories**:
- As a developer reading the docs, I want code I can copy that is known to compile, so that I never paste a stale API.
- As a reader, I want the docs to look like the console, in light or dark, so that Orvano feels like one product.
- As a contributor shipping a feature, I want one clear way to add a docs page with a compiled sample, so that my page only adds its own content.
- As a keyboard or screen reader user, I want every docs page to meet WCAG AA, so that I can read the docs without a mouse.

**Acceptance criteria** (the contract, each one checkable on its own):
- **AC-1**: `pnpm --filter @orvano/website build` writes a static site to `website/dist` and prints no warning about a missing `site`. `dist/docs/index.html` and `dist/docs/start/check-your-server/index.html` exist. `dist/index.html` sends the browser to `/docs/`. The sitemap lists both pages under `https://orvano.dev/docs/`.
- **AC-2**: `website/src/styles/tokens.css` is generated from `docs/design/design-system/tokens.json` by a script. The website `lint` fails when the committed file differs from what the script would write. `lint` also fails on any hex colour or colour function with literal values in `website/src` outside that generated file.
- **AC-3**: In both themes the page background is `bg`, body text is `ink`, links are `brand`, the top bar and sidebar are `surface` with a `border` hairline, and the current sidebar item is `brand-subtle` with `brand-ink` text. The top bar shows the placeholder mark (a 10px `brand` square with `radius-sm` corners) and "Orvano" in `ink`, weight 600, linking to `/docs/`. Body text is 16px IBM Plex Sans (Starlight's reading sizes), and code is 13px IBM Plex Mono.
- **AC-4**: The theme switch offers Auto, Dark and Light. Auto follows the OS. Light and Dark override the OS in both directions, and the choice survives a reload. With JavaScript off, the site shows the dark theme on any OS, because Starlight writes `data-theme="dark"` into every built page.
- **AC-5**: IBM Plex Sans and IBM Plex Mono load in weights 400, 500 and 600 from files in the site itself. Loading either page makes no request to another origin.
- **AC-6**: `/docs/` is a plain docs page (no hero) with one paragraph on what Orvano is, a note saying Orvano is pre alpha, and a "Start here" list that links to "Check your server" and to the GitHub repo. The sidebar has one group, "Start here", holding "Overview" and "Check your server".
- **AC-7**: `/docs/start/check-your-server/` explains `/healthz` and `/readyz`, shows a `curl` line and its JSON answer inline, and shows `website/samples/typescript/check-health.ts` through `<Sample>`. The code on the page equals the file's text exactly (apart from the last line break). The block's title is `check-health.ts` and its language is TypeScript.
- **AC-8**: `pnpm --filter @orvano/website typecheck` type checks every file under `website/samples/typescript/` with strict settings. A type error in a sample makes it exit non zero, which fails the CI `web` job.
- **AC-9**: `<Sample file="...">` fails the build with a message that names the file when the file is missing or its extension has no known language.
- **AC-10**: The website `lint` fails, naming the file and line, when a docs page has a fenced code block with no language or with a language outside the inline list, when a page uses `<Code>` directly, when a `<Sample>` points at a file that is not there, or when a sample file is shown by no page.
- **AC-11**: Code blocks, including their title tab and the terminal frame of shell blocks, sit on `surface-subtle` with a `border` hairline, `radius-md` corners and no shadow. Syntax colours come from the GitHub light and dark themes and reach 4.5 to 1 against the block background in both themes.
- **AC-12**: An axe scan with the WCAG 2.0 and 2.1 A and AA rules finds no violation on `/docs/` and `/docs/start/check-your-server/`, in light and in dark, at 1280 by 800, and on `/docs/` at 375 by 812. Every interactive element shows a visible, unclipped 2px `brand` focus ring.
- **AC-14**: The check scripts' failure paths are tested: a `node:test` suite runs each script against fixture folders and proves it fails on each rule it enforces and passes on a clean folder.
- **AC-13**: CI runs the scan in a `docs-e2e` job on every push and pull request. The existing `web` job still runs the website lint, typecheck and build.

## Decision

**Chosen option**: Option 1: sample files shown by a `<Sample>` component

Program code in the docs lives as real files under `website/samples/<language>/`, the website `typecheck` compiles them, and pages show them through one `<Sample>` component, so the code a reader copies is the code CI compiled.

Calls made in this spec (pick, why, runner up):
- **Sample runtime**: Node 26 with only erasable TypeScript (types that Node strips without a build), so `node check-health.ts` runs the file as shown. Runner up: a bundler step, which adds a build nobody needs.
- **Whole files only**: a page shows the whole sample file. Runner up: region markers that show a slice, left to feature 91.
- **Inline list is an allow list**: an unknown fence language fails, which forces a choice each time a new one appears. Runner up: a block list of program languages, which lets a new language slip through.
- **Import alias**: pages import the component as `@/components/Sample.astro`. Runner up: long relative paths from nested pages.
- **Example address**: pages use `https://orvano.example.com` (a reserved example domain). Runner up: `https://localhost`, which fails in Node until Caddy's local certificate is trusted.
- **Script tests**: `node:test` with fixture folders, no new dependency. Runner up: leave the failure paths to `/check verify` by hand, which a later edit can break silently.
- **Preview server for tests**: `astro preview` on port 3200. Runner up: a custom static server like the console's, which the docs site does not need because it has no host rules to copy.
- **JavaScript off**: the site shows the dark theme, as Starlight does by default. Runner up: a build hook that removes `data-theme` from every built page plus Expressive Code's dark mode media query, which keeps "follow the OS" but rewrites Starlight's output and changes how code block themes are picked.

**Implementation skills**: `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`)

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Files this feature creates or changes

| Path | What |
|---|---|
| `website/astro.config.mjs` | `site`, the root redirect, Starlight config (below). No Expressive Code options |
| `website/ec.config.mjs` | Every Expressive Code option (see "Code blocks") |
| `website/package.json` | Scripts and dev dependencies (below) |
| `website/tsconfig.json` | Adds the `@/*` alias to `./src/*`. `exclude` becomes `dist` and `samples` |
| `website/public/favicon.svg` | Replaced by a copy of `console/src/app/icon.svg` (the placeholder mark) |
| `website/samples/typescript/tsconfig.json` | Compiler settings for samples (below) |
| `website/samples/typescript/check-health.ts` | The first sample (below) |
| `website/scripts/tokens.mjs` | Writes or checks `src/styles/tokens.css` |
| `website/scripts/check-colours.mjs` | The raw colour guard |
| `website/scripts/check-samples.mjs` | The sample rules |
| `website/scripts/*.test.mjs`, `website/scripts/fixtures/` | `node:test` suites and fixture folders for the three scripts |
| `website/src/components/Sample.astro` | Shows a sample file |
| `website/src/components/SiteTitle.astro` | The placeholder mark and "Orvano", linking to `/docs/` |
| `website/src/styles/tokens.css` | Generated, never edited by hand |
| `website/src/styles/theme.css` | Maps Starlight's variables onto the tokens |
| `website/src/content/docs/docs/index.mdx` | The docs home. `src/content/docs/index.mdx` is deleted |
| `website/src/content/docs/docs/start/check-your-server.mdx` | The sample page |
| `website/playwright.config.ts`, `website/tests/docs.spec.ts` | The scan and the page checks |
| `website/README.md` | How to add a page and a sample |
| `.github/workflows/ci.yml` | Adds the `docs-e2e` job |
| `.prettierignore` | Adds `website/src/styles/tokens.css` |

### URL layout

- `site: "https://orvano.dev"`, no `base`. Docs content sits in `src/content/docs/docs/`, so every docs address starts with `/docs/`.
- `redirects: { "/": "/docs/" }` in the Astro config. Feature 92 replaces this with the landing page.
- Links between pages are written with a trailing slash (`/docs/start/check-your-server/`).
- Sidebar: `[{ label: "Start here", items: [{ slug: "docs" }, { slug: "docs/start/check-your-server" }] }]`. The home page sets `sidebar: { label: "Overview" }` in its front matter.
- Starlight config also sets `components: { SiteTitle: "./src/components/SiteTitle.astro" }`, `customCss` (see "Fonts") and `favicon: "/favicon.svg"`.

### Site title (`src/components/SiteTitle.astro`)

Replaces Starlight's title, which links to `/` (only the redirect page) and is coloured with the accent.
- A link to `/docs/` holding a `span` mark and the text "Orvano".
- The mark: `width` and `height` 10px, `background: var(--brand)`, `border-radius: var(--radius-sm)`, `aria-hidden="true"`. A span rather than an SVG, so it follows the theme and holds no literal colour.
- The text: `color: var(--ink)`, `font-weight: 600`, `font-size: var(--sl-text-h4)`, the gap to the mark `var(--space-2)`.
- The focus ring follows the rule in "Theme mapping".

### Token generation

`scripts/tokens.mjs` reads `tokens.json` and writes `src/styles/tokens.css`:
- Light colour values, spacing, radius, shadow and the two font families on `:root`.
- Dark colour values under `:root[data-theme="dark"]`. Starlight always writes `data-theme` as `light` or `dark` on `<html>` (Auto is resolved by its script), so this one rule makes the switch work in both directions.
- No `prefers-color-scheme` block. Starlight writes `data-theme="dark"` into the built HTML and its script swaps it, so `data-theme` is always present; with JavaScript off the dark rule above applies.
- The type scale as `--text-<name>`, `--text-<name>--line-height` and `--text-<name>--font-weight` on `:root` (the same names the console uses).
- `--check` exits 1 when the committed file differs. Scripts: `tokens` writes, `tokens:check` compares.

### Theme mapping (`src/styles/theme.css`)

Written outside any cascade layer, so it wins over Starlight's layered defaults (Starlight imports `customCss` unlayered and keeps its own variables in `@layer starlight.base`). One block with the selector `:root, ::backdrop` serves both themes, because the tokens themselves change with the theme. `::backdrop` is there because Starlight defines its variables on it too, for the search dialog's overlay.

| Starlight variable | Token |
|---|---|
| `--sl-color-white`, `--sl-color-gray-1`, `--sl-color-gray-2`, `--sl-color-text` | `ink` |
| `--sl-color-gray-3`, `--sl-color-gray-4` | `ink-muted` |
| `--sl-color-gray-5` | `border-strong` |
| `--sl-color-gray-6`, `--sl-color-gray-7`, `--sl-color-bg-inline-code` | `surface-subtle` |
| `--sl-color-black`, `--sl-color-bg` | `bg` |
| `--sl-color-bg-nav`, `--sl-color-bg-sidebar` | `surface` |
| `--sl-color-hairline`, `--sl-color-hairline-light`, `--sl-color-hairline-shade` | `border` |
| `--sl-color-accent`, `--sl-color-text-accent`, `--sl-color-bg-accent` | `brand` |
| `--sl-color-accent-low` | `brand-subtle` |
| `--sl-color-accent-high` | `brand-ink` |
| `--sl-color-text-invert` | `on-brand` |
| `--sl-color-backdrop-overlay` | `overlay` |
| `--sl-color-blue`, `--sl-color-purple` (note and tip asides) | `brand`, with `-low` as `brand-subtle` and `-high` as `brand-ink` |
| `--sl-color-green` | `success`, with `-low` as `success-subtle` and `-high` as `ink` |
| `--sl-color-orange` (caution aside) | `warning`, with `-low` as `warning-subtle` and `-high` as `ink` |
| `--sl-color-red` (danger aside) | `danger`, with `-low` as `danger-subtle` and `-high` as `ink` |
| `--sl-font` | `font-sans` |
| `--sl-font-mono` | `font-mono` |
| `--sl-text-code` | `text-mono` (13px) |
| `--sl-text-code-sm` | `text-mono-small` |
| `--sl-shadow-sm`, `--sl-shadow-md` | `none` |
| `--sl-shadow-lg` | `shadow-popover` (only the search dialog floats) |

Three rules beyond the variables:
- The current sidebar link (`[aria-current="page"]` inside the sidebar) gets a `brand-subtle` background, `brand-ink` text and weight 500. Starlight's default is a solid accent fill.
- `:focus-visible` gets a 2px `brand` outline with a 2px offset. Inside the sidebar pane, which scrolls and would clip an outer ring, the offset is Starlight's `--sl-outline-offset-inside` instead.
- Text and links on any `-subtle` background use `brand-ink` or `ink`, never the strong colour. Spec 0003 measured those pairs below AA, and dark `brand` on `brand-subtle` is 4.39 to 1.

Starlight's own text sizes and line heights stay as they are. If axe flags a pair, move that variable to the next stronger token in the same family. Never add a raw value.

### Fonts

`@fontsource/ibm-plex-sans` and `@fontsource/ibm-plex-mono` at the versions the console pins, listed in Starlight's `customCss` as `latin-400.css`, `latin-500.css` and `latin-600.css` for each family, before `tokens.css` and `theme.css`.

### Code blocks

All Expressive Code options live in `website/ec.config.mjs` (default export through `defineEcConfig` from `@astrojs/starlight/expressive-code`), never in `astro.config.mjs`. Reason: `<Code>` throws "options that are not serializable" when the Astro config holds a function option such as `customizeTheme`, which would break every `<Sample>`.
- `themes: ["github-dark", "github-light"]`, with Starlight's dark mode switch left on.
- `styleOverrides`: `borderRadius: "var(--radius-md)"`, `borderColor: "var(--border)"`, `codeFontFamily: "var(--font-mono)"`, `codeFontSize: "var(--text-mono)"`, and `frames: { frameBoxShadowCssValue: "none" }`.
- `customizeTheme` reads `tokens.json` and, for each theme, sets these theme colours to that theme's `surface-subtle` value: `editor.background`, `terminal.background`, `editorGroupHeader.tabsBackground`, `tab.activeBackground` and `titleBar.activeBackground`. So the editor, the title tab and the terminal frame all sit on the token, and Expressive Code's contrast correction (`minSyntaxHighlightingColorContrast`, default 5.5) measures against the real background. The values come from the JSON, so no colour is typed by hand.
- Shell languages (`bash`, `sh`) keep Expressive Code's terminal frame. Every other block uses the code frame.
- If a syntax colour still fails AA, raise the contrast setting. Never restyle syntax colours in CSS.

### `<Sample>` component

| Prop | Type | Meaning |
|---|---|---|
| `file` | string, required | Path under `website/samples/`, for example `typescript/check-health.ts`. Must be a plain string so the check script can read it |
| `title` | string, optional | Block title. Default: the file's base name |

- Loads sample files with `import.meta.glob("/samples/**/*", { query: "?raw", import: "default", eager: true })`. The path is relative to the Vite root (`website/`), so the keys look like `/samples/typescript/check-health.ts`. The component looks up `"/samples/" + file`.
- Language comes from one extension map in the component. Today: `.ts` to `ts`. A new language adds one line here and its own folder under `samples/`.
- Renders Starlight's `<Code code lang title>`, with the last line break trimmed.
- Missing file: throws `Sample "<file>" not found in website/samples/`. Unknown extension: throws `Sample "<file>" has no known language. Add its extension to Sample.astro.`

### Sample compile

`samples/typescript/tsconfig.json`: `strict`, `noUncheckedIndexedAccess`, `noEmit`, `target` `ES2024`, `module` and `moduleResolution` `NodeNext`, `verbatimModuleSyntax`, `erasableSyntaxOnly`, `skipLibCheck`, `types: ["node"]`, `include: ["**/*.ts"]`.

`check-health.ts` (reference version, the builder may tidy it but keeps the behaviour):

```ts
// Checks that your Orvano server is up.
// Run it with Node 26: ORVANO_URL=https://orvano.example.com node check-health.ts
const baseUrl = process.env.ORVANO_URL;
if (!baseUrl) {
  console.error("Set ORVANO_URL to your server's address, for example https://orvano.example.com.");
  process.exit(1);
}

const response = await fetch(new URL("/healthz", baseUrl));
if (!response.ok) {
  console.error(`Orvano answered ${response.status}. Check the server logs.`);
  process.exit(1);
}

const body = (await response.json()) as { status: string };
console.log(`Orvano is up: ${body.status}`);
```

### Scripts and dependencies (`website/package.json`)

| Script | Runs |
|---|---|
| `tokens` | `node scripts/tokens.mjs` |
| `tokens:check` | `node scripts/tokens.mjs --check` |
| `samples:check` | `tsc --noEmit -p samples/typescript` |
| `typecheck` | `astro check && pnpm run samples:check` |
| `lint` | `tokens:check`, then `check-colours.mjs`, then `check-samples.mjs`, then ESLint |
| `test` | `node --test scripts/` |
| `test:e2e` | `playwright test` |

The CI `web` job runs `pnpm -r test` after the typecheck (one new step). The console has no `test` script, so `pnpm -r` runs the website's only.

New dev dependencies: `@types/node` (major 26), `@playwright/test` and `@axe-core/playwright` at the exact versions `console/package.json` pins. New dependencies: the two Fontsource packages.

### `check-samples.mjs` rules

Reads every `.md` and `.mdx` file under `src/content/docs/` and every file under `samples/`. Both roots are relative to a folder given as the first argument (default: `website/`), so the tests can point it at fixtures. Prints every finding as `file:line message`, then exits 1 if there is any.
1. A fenced code block must name a language, and it must be on the inline list: `bash`, `sh`, `json`, `jsonc`, `yaml`, `toml`, `dotenv`, `http`, `text`, `diff`. The hint says to move program code to `website/samples/<language>/` and show it with `<Sample>`.
2. A page must not use `<Code` directly.
3. Every `<Sample file="...">` names a file that exists, and `file` is a plain string.
4. Every file under `samples/<language>/` except `tsconfig.json` is shown by at least one page.

### `check-colours.mjs` rules

Fails on a hex colour, or on `rgb`, `rgba`, `hsl`, `hsla`, `oklch`, `oklab`, `lab`, `lch` or `color` called with literal numbers. It reads `.css`, `.astro` and `.ts` files under `src/` whole, except `src/styles/tokens.css`. In `.md` and `.mdx` files it reads only `style=` attribute values and `<style>` blocks, so prose such as "#123" and heading anchors never trip it. `var(...)`, `color-mix` of token variables, `transparent` and `currentColor` pass. It takes the same root argument as `check-samples.mjs`, and `tokens.mjs --check` takes a target path for its tests.

### Pages

Voice follows the design system: plain, second person, sentence case, no exclamation marks.

- **Home** (`/docs/`, title "Orvano", sidebar label "Overview"): a paragraph saying Orvano is a backend you host yourself (auth, a Postgres database, storage, realtime, functions, webhooks, sites and email) built so AI coding agents can use all of it. A note aside: "Orvano is pre alpha. These docs grow with each release." A "Start here" heading with two links: Check your server, and the GitHub repo.
- **Check your server** (`/docs/start/check-your-server/`): what `/healthz` (the process is up) and `/readyz` (it can reach Postgres) answer, per spec 0002. "With curl": an inline `bash` block with `curl https://orvano.example.com/healthz` and an inline `json` block with `{"status":"ok"}`. "With TypeScript": the `<Sample>`, an inline `bash` block with the run line, and an inline `text` block with `Orvano is up: ok`. "If it fails": `/readyz` answers `503` with `{"status":"unavailable"}` while Postgres is unreachable, and the script prints the status code it got.

### Tests (`website/tests/docs.spec.ts`)

Playwright config mirrors the console's: Chromium only, `baseURL` `http://localhost:3200`, web server `pnpm exec astro preview --port 3200`, build first. Viewports are 1280 by 800, and 375 by 812 for the narrow scan. Colour checks read values from `tokens.json` and compare them, converted to `rgb(...)`, with the element's computed style. The theme is set through Starlight's `starlight-theme` storage key.
- **AC-12**: the axe scan on each page, theme and width listed in the AC. Tab to the first sidebar link, the theme select and the site title, and check that each has a 2px outline in `brand` and that the ring is not clipped (its box sits inside the visible viewport and the sidebar pane).
- **AC-1**: `/` lands on `/docs/`. A file check reads `dist/sitemap-0.xml` and finds both page addresses under `https://orvano.dev/docs/`.
- **AC-3**: computed styles: `body` background `bg` and colour `ink`, a content link `brand`, the top bar and sidebar `surface`, the current sidebar link `brand-subtle` background with `brand-ink` text, the title text `ink` at weight 600, the mark 10 by 10 in `brand`, body font size 16px with IBM Plex Sans first in the family, and code 13px with IBM Plex Mono first. Checked in both themes.
- **AC-4**: with the OS emulated dark and Light chosen, `body` background is the light `bg`, and the reverse. After a reload the choice holds. A second context with JavaScript off shows the dark `bg` with the OS emulated light, and again with it dark.
- **AC-5**: no request leaves the page's origin on either page.
- **AC-6**: the home page has no hero, holds the pre alpha note, and its "Start here" list links to `/docs/start/check-your-server/` and the GitHub repo. The sidebar shows "Start here" with "Overview" and "Check your server".
- **AC-7**: the sample block's `.ec-line` elements, their text joined with `\n`, equal the text of `samples/typescript/check-health.ts` without its last line break. The block title is `check-health.ts`.
- **AC-11**: the code block's editor, title tab and the terminal frame have the `surface-subtle` background, a `border` border colour, `radius-md` corners and `box-shadow: none`, in both themes.

`node:test` suites (`scripts/*.test.mjs`) cover **AC-2**, **AC-8**, **AC-9** and **AC-10** with fixture folders under `scripts/fixtures/`: a clean folder that passes, and one folder per rule that fails (a `ts` fence, a fence with no language, a direct `<Code>`, a `<Sample>` to a missing file, an unshown sample, a hex in a `.css` file, a stale `tokens.css`). Prose with `#123` in a `.mdx` file passes. The suite also runs `tsc` on a fixture sample with a type error and expects a non zero exit, and builds nothing: AC-9's build failure is checked by `/check verify`.

### CI

A `docs-e2e` job that mirrors `console-e2e`: install, `pnpm --filter @orvano/website build`, install Chromium, `pnpm --filter @orvano/website test:e2e`, upload `website/playwright-report/` on failure. The `web` job gains one step, "Test", running `pnpm -r test`.

### API surface

| Surface | Inputs | Outputs | Key errors |
|---|---|---|---|
| `<Sample>` | `file` (required), `title` (optional) | A titled, highlighted code block | Build fails on a missing file or unknown extension |
| `scripts/tokens.mjs` | `--check` (optional) | `src/styles/tokens.css`, or exit 1 on drift | Exit 1 with the command to run |
| `scripts/check-samples.mjs` | none | Findings as `file:line message` | Exit 1 on any finding |
| `scripts/check-colours.mjs` | none | Findings as `file:line message` | Exit 1 on any finding |
| `samples/typescript/check-health.ts` | `ORVANO_URL` | `Orvano is up: ok` | Exit 1 when the variable is missing or the answer is not 2xx |

### Value sourcing

| Action | Value produced or displayed | Source |
|---|---|---|
| Build | Site origin `https://orvano.dev`, docs prefix `/docs/` | `docs/design/spec.md` (domains table) |
| Build | Root redirect target | This spec, "URL layout" |
| Token generation | Colours, spacing, radius, shadow, fonts, type scale | `docs/design/design-system/tokens.json` |
| Theme | Which token each Starlight variable gets | This spec, "Theme mapping" |
| Theme | Light or dark | Starlight's `data-theme` on `<html>`: its script sets it from the switch or the OS, and the built HTML carries `dark` when JavaScript is off |
| Fonts | Font files and family names | The Fontsource packages. The names match `tokens.json` |
| Code blocks | Syntax colours | The bundled `github-light` and `github-dark` themes |
| Code blocks | Block background | `surface-subtle` from `tokens.json` |
| `<Sample>` | Code text | The file under `website/samples/` |
| `<Sample>` | Language | The extension map in `Sample.astro` |
| `<Sample>` | Title | The `title` prop, else the file's base name |
| Sample | Server address | The `ORVANO_URL` environment variable |
| Sample | Health body `{"status":"ok"}` | Spec 0002, AC-2 |
| Pages | Example address `https://orvano.example.com` | This spec, "Decision" |
| Pages | Home and sample page text | This spec, "Pages" |
| Pages | `/readyz` failure body | Spec 0002, AC-3 |
| Header | Mark and site name | Design system README, "Logo" |
| Header | Title size, colour, weight, link target | This spec, "Site title" |
| Code blocks | Frame, tab and terminal colours, radius, shadow | `tokens.json` through `ec.config.mjs`, this spec, "Code blocks" |
| Favicon | The mark as SVG | `console/src/app/icon.svg` |
| Header | GitHub link | The existing `astro.config.mjs` |
| Lint | Inline language list | This spec, "`check-samples.mjs` rules" |
| Tests | Playwright and axe versions | `console/package.json` |
| Tests | Port 3200 | This spec, "Tests" |

### Key invariants

- Program code on a docs page always comes from a file under `website/samples/` that CI compiles. Nothing else may show program code.
- `tokens.css` is only ever written by `scripts/tokens.mjs`.
- No raw colour appears in `website/src` outside `tokens.css`.
- Every docs content page's address starts with `/docs/`. Only the root redirect and Astro's `/404.html` sit outside it.
- A docs page makes no request to another origin.

### Security model

The site is public, static and read only. It has no secrets and no user data. The sample reads the server address from the reader's own environment and sends nothing but a `GET` to that address.

### Configuration required

None for the site. The sample reads `ORVANO_URL` (the address of the reader's Orvano server) when the reader runs it.

### Critical test scenarios

- Happy path: build the site, open `/docs/start/check-your-server/`, the block shows `check-health.ts` word for word, verifies **AC-1**, **AC-7**
- Failure: a sample with a type error, `tsc` exits non zero (`node:test`), verifies **AC-8**, **AC-14**
- Failure: a `ts` fence, an unshown sample, a direct `<Code>`, a missing `<Sample>` file, each fails `check-samples` with the file and line (`node:test`), verifies **AC-10**, **AC-14**
- Failure: point `<Sample>` at a missing file, the build fails naming it (`/check verify`), verifies **AC-9**
- Failure: a stale `tokens.css`, and a hex colour in a `.css` file, each fails its check (`node:test`), verifies **AC-2**, **AC-14**
- Theme: OS dark with Light chosen shows light tokens, the reverse, a reload, and JavaScript off showing dark on a light OS (Playwright), verifies **AC-4**
- Look: computed colours, sizes, the title and the mark match the tokens (Playwright), verifies **AC-3**, **AC-6**
- Code frame: editor, tab and terminal frame on `surface-subtle`, `border`, `radius-md`, no shadow (Playwright), verifies **AC-11**
- Accessibility: axe finds nothing on both pages in both themes, and the focus ring is 2px `brand` and unclipped (Playwright), verifies **AC-12**
- Network: both pages load with no request to another origin, verifies **AC-5**

## Build plan

Tracer Bullet: step 1 runs the whole pipe (sample file, compile, page, build) with no theme, then each later step thickens one strand.

1. Set `site`, move the home page under `docs/`, add the root redirect and the sidebar. Add `samples/typescript/` with its `tsconfig.json` and `check-health.ts`, `Sample.astro`, the `@/*` alias, the sample page, and `samples:check` inside `typecheck`, satisfies **AC-1**, **AC-7**, **AC-8**, **AC-9**
2. Add `check-samples.mjs` and run it in `lint`, with its `node:test` suite and fixtures and the `test` script, satisfies **AC-10**, **AC-14**
3. Add `tokens.mjs`, generate `tokens.css`, add `check-colours.mjs`, run both in `lint`, add their tests, add the file to `.prettierignore`, satisfies **AC-2**, **AC-14**
4. Add the fonts, `theme.css`, `SiteTitle.astro` and its `components` entry, the favicon, and `ec.config.mjs`, satisfies **AC-3**, **AC-4**, **AC-5**, **AC-11**
5. Write the home page, satisfies **AC-6**
6. Add the Playwright config and `tests/docs.spec.ts` with every check in "Tests", then fix what axe finds by moving variables to stronger tokens, satisfies **AC-12** (and locks **AC-1**, **AC-3**, **AC-4**, **AC-5**, **AC-6**, **AC-7**, **AC-11**)
7. Add the `docs-e2e` job and the `Test` step in the `web` job, and update `website/README.md` with how to add a page and a sample, satisfies **AC-13**, **AC-14**

## Consequences

**Positive**:
- A reader can only ever copy code that compiled on the commit that built the page.
- Every later feature adds a page and a sample file with no new tooling.
- Docs addresses are final from the first page, so `docs_url` values in API errors (feature 8) never break.
- The docs and the console share one set of tokens and one accessibility bar.

**Negative / tradeoffs**:
- You own two components, three scripts and their tests. They are small, but they are yours to keep working.
- Expressive Code options live in their own `ec.config.mjs`, apart from the rest of the Starlight config. That is a rule of `<Code>`, not a choice.
- The theme leans on Starlight's variable names and one sidebar selector. A Starlight upgrade can shift them. The axe scan catches a contrast break, not a look that drifts.
- The console and the docs site each have their own token script reading the same JSON.
- A page can only show a whole sample file, so samples must stay short.
- Compile only proves the types, not that the sample works against a live server.
- The inline list is strict. The first page that needs SQL or another language must add it on purpose.
- Until the landing page exists, `/` is a redirect page.
- With JavaScript off, a reader on a light OS gets the dark theme. Dark meets AA, so the page stays readable, just not in the reader's preferred scheme.

**Neutral**:
- The docs body is 16px while the console's is 14px, by choice.
- The design system README names Google Fonts, but the console and the docs both host the fonts themselves.

## Follow-up

- [ ] Feature 91 (machine readable docs): decide whether CI also runs samples, how Dart and C# samples compile, and whether SQL blocks are checked or join the inline list.
- [ ] Feature 90 (docs site complete): the docs host must answer `/docs/x` and `/docs/x/` alike.
- [ ] Feature 92 (landing page): replace the root redirect.
- [ ] Feature 21 (TypeScript SDK): add the SDK as a workspace dependency of the website so samples can import it.
- [ ] Update the design system README: fonts are self hosted with Fontsource, not loaded from Google Fonts.
- [ ] If a third consumer of `tokens.json` appears, move the two token scripts into one shared generator.
- [ ] After the build, `/sync` records the sample rules and the theme rules in `website/AGENTS.md`.
