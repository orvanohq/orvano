# 0074. Console on Vite

**Date**: 2026-12-14
**Status**: Accepted

## Summary

The console moves from a Next.js static export to a Vite single page app (one HTML page whose JavaScript draws every screen) with React Router. `orvano` keeps serving it at `/console` with almost the same rules, because the build still writes one `index.html` per page. The move keeps what Next.js did for free (page titles, the route announcement for screen readers, focus and scroll on navigation, the theme on first paint) and ships the console UX fixes the owner accepted from the 2026-12-14 research report: a labelled sidebar that folds to an icon rail on pages with a secondary panel, a project switcher, panels in their own sticky column, a Settings panel area, one tab strip, one way to show times, and shared loading, error and empty states. It lands as three pull requests, each green on its own: the migration, then the shell, then the shared patterns.

## Requirements

**User stories**:
- As the owner, I want the console built with Vite instead of Next.js, so that the dashboard, which needs no server rendering and no search indexing, carries a lighter toolchain.
- As a self hoster, I want `/console` to keep working from the same image, with reloads, deep links and the not found page as before, so that the upgrade changes nothing for me.
- As a developer using the console, I want labelled navigation where there is room, a rail where a page needs the width, and a quick way to move between projects, so that I find pages without decoding icons.
- As a keyboard or screen reader user, I want page changes announced, focus placed on the new page, and the skip link to land on the content, so that I keep my place.
- As a contributor, I want one tab strip, one time format and one set of state components, so that a new page does not copy them again.

**Acceptance criteria** (the contract, each one checkable on its own):

*Pull request 1: the migration*

- **AC-1**: `pnpm --filter @orvano/console build` runs Vite and writes `console/out` with `index.html`, one `<path>/index.html` for every page in the page list (`src/router/pages.ts`), each with its own `<title>{title} · Orvano</title>`, a `404.html` titled `Page not found · Orvano`, `icon.svg`, and content hashed JavaScript, CSS and font files under `out/assets/`. Nothing in `console/` imports `next`, `next/*` or `next-themes`, and no Next.js config, `next-env.d.ts` or `src/app/` folder remains; ESLint refuses those imports.
- **AC-2**: `orvano` serves the build at `/console` by the spec 0003 HTTP surface table unchanged, except that files under `/console/assets/` (not `/console/_next/static/`) carry `Cache-Control: public, max-age=31536000, immutable`. Reloading any page, `/console/project/database/?project=prj_…` included, renders it. A path that is not a page answers `404` with `404.html`, and the app shows the not found page. `ConsoleFilesTests`, `serve-export.mjs` and its spec, and `deploy/smoke-test.sh` match. Caddy and Compose do not change.
- **AC-3**: Every link and every programmatic move inside the console changes the page without a document reload and without a request that answers 4xx; every address carries the `/console` base path. An address under `/console/` without its trailing slash that the router reaches (the dev server, a hand typed link) is replaced by the slash form without a history entry.
- **AC-4**: `document.title` is `{title} · Orvano` for the page the router shows, on first load and after every move, taken from the page list. Entry pages keep their own titles (Sign in, Join, Set up Orvano, Reset your password, Choose a new password, Approve a CLI sign in, Connect an agent, Unsubscribe); the kit is `Base components`; the not found page is `Page not found`.
- **AC-5**: A *page change* is a committed move, `push`, `replace`, Back or Forward alike, whose path or `project` parameter differs from the previous committed location (the hash never counts). After a page change, a visually hidden `role="status"` (polite) region in the root layout announces the new page's title. The first committed location announces nothing, and a move that changes only other query parameters announces nothing. A redirect the gate or guard makes after the first location (to sign in, to Projects) is a page change.
- **AC-6**: On a page change, focus goes to the first `h1` inside `main#main` once it renders (the `h1` carries `tabIndex={-1}`), waiting up to 5 seconds; if none renders, focus goes to `main#main`. If the user moves focus themselves while it waits, it stops. A move that changes only other query parameters (filters, `?row=`, `?file=`, `?table=`) leaves focus where it is.
- **AC-7**: A link or `push`/`replace` that is a page change scrolls the window to the top; one that changes only other query parameters keeps the scroll position, as does any call that passes `scroll: false` (today's call sites keep their marks). Back and Forward restore the scroll position each history entry had. Code that rewrites the address outside the router (`window.history.replaceState` in the invite, reset password and GitHub pages) keeps `window.history.state`, so the router's entry keys survive.
- **AC-8**: An inline script in `index.html` sets `data-theme` and `color-scheme` from `localStorage["orvano-theme"]` (or the OS) before the first paint. The console's own `ThemeProvider` replaces next-themes with the same storage key, values and behaviour, so spec 0003 AC-6 holds unchanged, and the browser console shows no React warning about script tags.
- **AC-9**: `pnpm --filter @orvano/console dev` serves the console at `/console/` on the port in `PORT` (5173 when unset) with hot reload. When `ORVANO_API_URL` is set, the dev server proxies `/v1` (WebSocket upgrades included), `/mcp`, `/oauth/` and `/.well-known/` to it; without it there is no proxy. The AppHost `console` resource starts it, and signing in, the CSRF check and a realtime socket work through it.
- **AC-10**: `lint` runs the token check, the colour check and ESLint with zero warnings, on a flat config without `eslint-config-next` that turns on exactly the rules the Next config turned on for this code, minus `@next/next/*` and `import/no-anonymous-default-export`: typescript-eslint recommended (with `no-explicit-any` as an error), the 17 `react` rules, the 16 `react-hooks` rules (the React Compiler rules included, as today) and the 6 `jsx-a11y` rules, plus `no-restricted-imports` for `next`, `next/*`, `next-themes`, and React Router's hooks and `Link` outside `src/router/`. `typecheck` runs `tsc --noEmit` under `strict`. Both run in the CI `web` job.
- **AC-11**: The console imports the workspace packages `orvano` and `@orvano/management` from their TypeScript source, with no build step for them; an edit to SDK source shows in the dev server and in the next build.
- **AC-12**: The `orvano` image builds the console with Vite in its Node stage (no `NEXT_TELEMETRY_DISABLED`) and copies `console/out` to `/app/console`; the CI jobs keep their names (`web`, `console-e2e`, `images`, `smoke`), and `.github/scripts/ci-changes.sh` sends console changes to the same jobs as today.
- **AC-13**: The whole Playwright and axe suite passes against the Vite build, changed only where it named Next.js details (route data `.txt` files, `/_next/static/`), plus new tests for AC-3 to AC-8. The session gate, the CSRF header on every `POST`, `PATCH` and `DELETE`, `safeNext` and the sign in, invite, device and authorize pages behave exactly as before (Beta tier tests).

*Pull request 2: the shell*

- **AC-14**: The main sidebar takes its state from the window width and the page kind, where a page is a *panel page* when its page list entry has `panel` set (every Database, Storage and Functions page and every Settings page) and a *plain page* otherwise (every instance page and every other project page):

  | Width | Plain page | Panel page |
  |---|---|---|
  | 1280 px and wider | docked and expanded, 240 px with labels | docked as the 56 px icon rail |
  | 768 to 1279 px | the icon rail; the toggle opens the labelled list as a sheet | the same |
  | below 768 px | hidden; the toggle opens the drawer | the same |

  The kit, the not found page and the entry pages have no sidebar and no toggle.
- **AC-15**: One toggle button sits at the far left of the top bar at every width, named `Sidebar`, with `aria-expanded` (the docked expanded state at 1280 px and wider, the sheet's open state below) and `aria-controls` naming the navigation. Its tooltip reads `Collapse sidebar`, `Expand sidebar` or `Open sidebar`, with the shortcut (`⌘B` on macOS, `Ctrl+B` elsewhere). ⌘B or Ctrl+B does the same, except when focus is in an `input`, `textarea`, `select` or `contenteditable` element or inside an open dialog or sheet. Focus stays on the button after a toggle.
- **AC-16**: At 1280 px and wider a toggle is remembered in `localStorage["orvano:sidebar"]` as JSON `{"plain": "expanded" | "collapsed", "panel": "expanded" | "collapsed"}`, writing only the field of the current page kind. A missing field, or a value that does not parse, means the default for that kind. Below 1280 px nothing is written. Crossing below 1280 px closes any sheet and shows the rail; crossing back restores the remembered or default state.
- **AC-17**: A toggle animates the width over 150 ms ease out; a change caused by moving to another page kind, by a resize or by the first paint applies at once. Under `prefers-reduced-motion: reduce` nothing animates.
- **AC-18**: Expanded, each item shows its icon and label, 36 px high, its visible text as its accessible name, and no tooltip; as the rail, each item has an `aria-label` and a tooltip, and one tooltip provider ensures only one tooltip shows at a time. The current item carries `aria-current="page"` with `bg-brand-subtle text-brand-ink`. Separators follow Overview, Sites and Email; Settings sits at the bottom. The "Projects" back item is gone. The AI item reads `Approvals` and, expanded, shows the pending count as a badge whose name says it in words ("Approvals, 2 pending approvals"). Overview uses the `Gauge` icon. The rail scrolls vertically when it overflows. The navigation landmark keeps its name (`Project` or `Instance`).
- **AC-19**: In a build from `vite build`, Overview and Sites (`stub: true` in the page list) are absent from the sidebar and the sheet, and their addresses render a `Navigate` with `replace` to the same project's Database page (`projectHref`), once the guard has a valid project (without one, the guard's own redirect to Projects applies). The dev server still shows them. A project card and the New project dialog open the project's Database page.
- **AC-20**: On project pages the top bar shows a project switcher in place of the project name: a button with the name (the ID while it loads, the ID as its title text) and a chevron, named `{name}, switch project`. It opens a popover with a search field (`Search projects`), every project from `useAllProjects()` with the current one checked, a separator, `All projects`, and for developers and up `New project`, which opens the New project dialog. Choosing a project goes to the landing page of the current area in that project (for example from `/project/database/schema/?table=recipes` to `/project/database/?project=<new>`), keeping no other parameter. The switcher shows on project pages only, and every project page has an area. Choosing a project is a page change (AC-5, AC-6: the new page's title is announced and focus goes to its `h1`); Escape or a click outside closes the popover and returns focus to the button. Arrow keys and Enter work, and loading, no match and load failed states show.
- **AC-21**: From 1024 px, a panel page shows its secondary panel (Tables, Buckets, Functions, Settings) as a 224 px column between the sidebar and `main`, outside `main`, as a `nav` landmark named after it, sticky under the top bar with its own scroll. It mounts only at 1024 px and wider (a `matchMedia` store, not CSS hiding) and only once the project has loaded (`useProject(id).isSuccess`); until then the column is an empty box of the same width, so nothing shifts. Items that depend on the role wait for it. "Skip to main content" lands in `main`, past the panel.
- **AC-22**: Below 1024 px no panel column shows. The area shows a picker button at the top of `main` (`Table: recipes`, `Bucket: photos`, `Function: hello`, `Settings: API keys`, or `Tables`, `Buckets`, `Functions` when nothing is chosen) that opens the same panel in a left sheet; choosing an item closes it, and closing returns focus to the button.
- **AC-23**: Project Settings is a panel area with one page each: General (`/project/settings/`), Platforms, API keys, Agent tokens, Signing keys, Members and, for admins only, Delete project, at `/project/settings/platforms/`, `api-keys/`, `agent-tokens/`, `signing-keys/`, `members/` and `delete/`. Each section behaves as it does today; a viewer or developer who opens `delete/` is sent to General.
- **AC-24**: Below 640 px the table, bucket and function page headers put the title on its own row and wrap their actions under it, through the shared `PageHeader`.

*Pull request 3: shared patterns*

- **AC-25**: One `SectionNav` component draws the Auth, table, bucket, function and Email tabs: links with `aria-current="page"` and the 2 px brand underline, horizontal scroll with the current tab scrolled into view, an inset focus ring that is never clipped, and below 640 px a fade on the edge that overflows plus a `More` menu for the tabs that do not fit. Radix `Tabs` remain only for views inside one page. Logs' Search and Live modes become a single choice toggle group with `aria-pressed`, the chosen one on `bg-surface`, never the brand fill.
- **AC-26**: Every date and time the console shows, except log and build log timestamps (absolute to the millisecond, mono), goes through `<When>` from `src/lib/time.ts`: a `<time dateTime>` element showing relative text under 24 hours (`3 min ago`, `in 5 min`) through `Intl.RelativeTimeFormat` in the browser's locale, otherwise a short date with a 24 hour time (`Nov 27, 14:02`, with the year when it is not the current one), the full ISO time in a tooltip, `tabular-nums`, and relative text refreshed every 60 seconds by one shared timer.
- **AC-27**: Loading, error and empty states use shared components from `src/components/states/`: tables and lists show 36 px skeleton rows with their own columns after a 300 ms delay; other parts show a `role="status"` line `Loading {thing}…`; every load failure shows `LoadError` with the API's `hint` and a `Try again` button that refetches (the Tables, Buckets and Functions panels included); an empty page or area shows `EmptyState` (an `h2` without a full stop, one sentence, at most one primary action), and an empty section inside a card shows one muted line. No bare `Loading…` text remains outside these components.
- **AC-28**: Pages use a shared `Page` container: `full` width for tables, logs, streams and editors (Logs, Users, Audit log, Webhooks, Approvals, Rows, SQL console, Files, Runs), `form` width (1280 px cap, single fields at most 640 px) for settings and forms. `DialogContent` takes a `size` of `sm` (400 px), `md` (448 px, the default), `lg` (640 px) or `xl` (768 px), replacing the ad hoc `max-w-*` overrides.

*Every pull request*

- **AC-29**: Axe (WCAG 2.0, 2.1 and 2.2 A and AA) reports zero violations in both themes on every page the suite scans, and in the states this feature adds: expanded sidebar, rail, sidebar sheet, drawer, switcher open, panel column and picker sheet. Every control added here works by keyboard with a visible focus ring.

## Decision

**Chosen option**: Option 1: React Router in data mode, one HTML file per page written at build time, the host rules kept.

The console becomes a Vite 8 single page app with React Router 8 in data mode (`createBrowserRouter`, no framework mode), whose build writes a copy of `index.html` for every page in a data only page list, so `orvano` keeps serving plain files under the same rules and only its immutable asset prefix changes.

**Implementation skills**: `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `tailwind-4-docs` (`Lombiq/Tailwind-Agent-Skills`, `.claude/skills/tailwind-4-docs/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`) · `playwright-cli` (`microsoft/playwright-cli`, `.claude/skills/playwright-cli/`) · `aspire` (`microsoft/aspire-skills`, `.claude/skills/aspire/`)

`nextjs-app-router-patterns` no longer applies to the console; `console/AGENTS.md` drops it.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

**Data model sketch**: none on the server. No migration. The browser keeps two values: `orvano-theme` (unchanged) and `orvano:sidebar` (AC-16).

### Toolchain

| Part | Choice |
|---|---|
| Bundler and dev server | Vite 8 (`vite`), `@vitejs/plugin-react` 6 without the React Compiler |
| Router | `react-router` 8, data mode: `createBrowserRouter(routes, { basename: "/console/" })` and `RouterProvider` |
| CSS | `@tailwindcss/vite` 4.3 in `vite.config.ts`; `@tailwindcss/turbopack` goes. `src/app/globals.css` moves to `src/styles/globals.css`; `components.json` points there and sets `rsc: false` |
| Theme | the console's own `src/shell/theme.tsx` (`ThemeProvider`, `useTheme`), about 60 lines; next-themes goes |
| Lint | ESLint 10 flat config (AC-10): `typescript-eslint`, `eslint-plugin-react`, `eslint-plugin-react-hooks`, `eslint-plugin-jsx-a11y`, `globals`. The rule list is the one `eslint --print-config` showed under the Next config on 2026-12-14 (recorded in a comment in `eslint.config.mjs`), minus the `@next/next` rules |
| Types | `tsc --noEmit`; `tsconfig.json` drops the `next` plugin and `.next` includes, sets `"types": ["vite/client", "node"]`, target `ES2022`, and includes `vite.config.ts` |
| Versions | pin exact versions in `console/package.json` like today's dependencies, the newest at build time (`vite` 8.4, `@vitejs/plugin-react` 6.3, `react-router` 8.5, `@tailwindcss/vite` 4.3.5 when this was written) |

### Files and folders

| Path | What it is |
|---|---|
| `console/index.html` | Vite's entry: `lang="en"`, charset, viewport, `<title>Orvano</title>` (each page's copy gets its own), description, `<link rel="icon" href="%BASE_URL%icon.svg" type="image/svg+xml">`, the inline theme script (from `src/shell/theme-script.ts`, inserted by the page plugin so there is one copy of it), `<div id="root">`, `<script type="module" src="/src/main.tsx">` |
| `console/vite.config.ts` | `base: "/console/"`, `build.outDir: "out"`, `emptyOutDir`, `resolve.alias` `@` to `src`, the React and Tailwind plugins, the page plugin, and `server` (port, proxy) |
| `console/scripts/pages-plugin.ts` | The Vite plugin, `enforce: "post"`, build only for the copies: in `transformIndexHtml` it inserts the theme script; in `writeBundle` (after Vite has copied `public/`) it reads `out/index.html` and writes `out/<path>/index.html` for every page in `pages.ts` (the root page rewrites `out/index.html` itself) and `out/404.html`, each with its `<title>` set (HTML escaped; `404.html` gets `Page not found · Orvano`; the description is the same everywhere). `#root` holds a static `Loading the console…` line that React replaces on its first render |
| `console/public/icon.svg` | The favicon (moved from `src/app/icon.svg`) |
| `console/src/main.tsx` | Fonts and CSS imports, `createRoot`, `RouterProvider` |
| `console/src/router/pages.ts` | The page list, data only (no React, no Lucide): for each page key its `path` (with trailing slash), `title`, `frame` (`console` or `entry`), `rail` (`instance`, `service` or `none`), and optional `area` (the service key a project page belongs to), `panel` (`database`, `storage`, `functions`, `settings`) and `stub`. `nav.ts` takes its titles and routes from here, so each lives once |
| `console/src/router/routes.tsx` | The route objects, generated from `pages.ts` (no path is written here): the root layout route with `HydrateFallback` (nothing) and an `ErrorBoundary`, then the `console` frame layout (shell), the `entry` frame layout, the `project` layout (guard and upload tray), the Database, Storage and Functions area layouts, and one route per page whose `lazy` imports its page component. A `Record<PageKey, LazyPage>` makes a page without a component a type error. Each route's `handle` is its page list entry. A `*` route renders the not found page in the console frame |
| `console/src/router/navigation.tsx` | The one adapter over React Router with the shapes the code already uses: `usePathname()` (path without `/console`), `useSearchParams()` (read only `URLSearchParams`), `useRouter()` returning one memoised `{ push(href, { scroll }?), replace(href, { scroll }?), back() }` built on `useNavigate()` (stable in a data router, so effects that list `router` do not rerun), `Link` (React Router's `Link` behind Next.js's props, `href` and `scroll`, so call sites do not change; `preventScrollReset` defaults to "not a page change", and `scroll={false}` forces it), and `usePage()` (the deepest match's `handle`). `href` and `to` are always paths inside the console without `/console` (never absolute, never `/console/…`), as `safeNext` returns them |
| `console/src/router/page-effects.tsx` | In the root layout: the title (AC-4), the announcer region (AC-5), the focus move (AC-6), the trailing slash fix (AC-3), and React Router's `ScrollRestoration` (AC-7) |
| `console/src/router/error-page.tsx` | The root `ErrorBoundary`: a failed dynamic import (an open tab after an upgrade asks for a chunk that is gone) shows "The console was updated. Reload to get the new version." with a Reload button; any other error shows "Something went wrong" with Reload and a link to Projects. Both in the entry card style, both with an `h1` |
| Page components | Every `src/app/**/page.tsx` body moves into its feature folder (folder by feature): entry pages to `src/auth/entry/` (`sign-in-page.tsx`, …) and `src/agent-authorize/`, the kit to `src/kit/`, the Projects page to `src/projects/`, the not found page to `src/shell/not-found-page.tsx`. Layout files become layout route components in `src/shell/`, `src/auth/entry-frame.tsx` and the area frames. `src/app/` is deleted |
| `console/scripts/serve-export.mjs` | Same rules, immutable prefix `/assets/` |
| `server/src/Orvano.Host/ConsoleFiles/ConsoleFilesEndpoints.cs` | `ImmutableAssetsPrefix` becomes `/assets/`; the not built hint stays true (`out` is still the folder) |
| `server/tests/Orvano.IntegrationTests/ConsoleFilesTests.cs` | Fixture `assets/app.js` instead of `_next/static/app.js`; the `/console/index.txt` case becomes `/console/icon.svg` (`image/svg+xml`) |
| `deploy/orvano.Dockerfile` | The console stage without `ENV NEXT_TELEMETRY_DISABLED=1`; everything else stays (`out` to `/app/console`) |
| `deploy/smoke-test.sh` | The `index.txt` step becomes `GET /console/project/logs/` with `<title>Logs · Orvano</title>`; the asset grep looks for `/console/assets/[^"]+\.js` |
| `console/.gitignore`, root `.prettierignore` | Drop `.next/` and `next-env.d.ts`; keep `out/`; ignore `node_modules/.vite` if absent |
| `console/package.json` scripts | `dev`: `vite`; `build`: `vite build`; `typecheck`: `tsc --noEmit` (no `next typegen`); `lint` and `test:e2e` unchanged |
| `console/playwright.config.ts` | Unchanged: `serve-export.mjs` on port 3100 serving `out/` |
| `server/src/Orvano.AppHost/AppHost.cs` | The `console` resource stays `AddJavaScriptApp(..., "dev")` with `PORT` and `ORVANO_API_URL`; the comments say Vite |

### Serving and routing

- **Per page HTML.** The build writes one `index.html` per page so the host's static rules (slash redirect, `404.html`, `no-cache` on HTML) work unchanged and every page has its title before JavaScript runs. All copies load the same hashed bundle; the router decides what to draw from the address. A copy for an unknown page is never written, so the host's `404` stays honest.
- **Base path.** Vite `base: "/console/"` puts every asset under `/console/assets/`; the router's `basename: "/console/"` means routes and links are written without `/console` (`to="/project/logs/"`), as today; the trailing slash makes a link to `/` write `/console/`, not `/console`. `safeNext` keeps using `basePath`, which `src/auth/session.ts` takes from the router adapter.
- **Code splitting.** Each page route imports its component through `lazy`; the router finishes loading it before it commits the move, so no half drawn page shows. Shared shell code is in the main chunk.
- **Trailing slash.** Page paths keep their trailing slash; React Router matches with or without it, and the root layout replaces a path without it (AC-3).
- **Not found.** The `*` route has `notFoundPage` as its `handle` (title `Page not found`, console frame, no navigation) and renders the not found page in the console frame: top bar without toggle or switcher, no sidebar, as today.
- **Pending moves.** No pending indicator: the router keeps the old page until the new chunk loads, which on the same host is quick.
- **Hydration leftovers.** `useProjectId()` drops its `loading` state and the `useSyncExternalStore` hydration check (there is no prerendered HTML); it answers `valid` or `invalid`. `Suspense` wrappers around search parameter readers are no longer required; leave existing ones unless they are in code this feature rewrites.
- **Dev server host.** `server.host` stays Vite's default (localhost) and `server.allowedHosts: true` (dev only), so the AppHost's endpoint reaches it under any local name. Vite answers `/console` without the slash with `404`, so the page plugin's dev middleware redirects it to `/console/` (`308`), as the host does.
- **Dev proxy.** `server.proxy` in `vite.config.ts`, only when `ORVANO_API_URL` is set: `/v1` (with `ws: true`, for realtime), `/mcp`, `/oauth`, `/.well-known`, each to that URL with `changeOrigin: false`, so the API sees the dev server's host and the browser's `Origin`, which the AppHost already allows (`Auth__AllowedOrigins__0`, `Api__PublicUrl`). `server.port` reads `PORT` (default 5173) with `strictPort: true`.

### Navigation effects (root layout)

- **Title.** A layout effect on every location sets `document.title` from `usePage().title` plus ` · Orvano`.
- **Page change key.** `pathname + "?project=" + project parameter`, read from the committed location. The first committed location only records the key; every later location whose key differs (push, replace or pop) fires AC-5, AC-6 and the scroll reset.
- **Announcer.** A visually hidden `<div role="status" aria-live="polite" aria-atomic="true">`, rendered once in the root layout (so entry pages get it too). On a page change it clears, then on the next frame writes the page title.
- **Focus.** On a page change, look for `main#main h1`; if it is not there yet, watch `main` with a `MutationObserver` for up to 5 seconds. When found, call `focus({ preventScroll: true })`. Give up early when `document.activeElement` changes to anything but `body` or the element focus was on at the move. If the time runs out, focus `main#main`. `PageHeader` and every other page `h1` get `tabIndex={-1}` and `outline-none`.
- **Scroll.** React Router's `ScrollRestoration` with its default key (the history entry). `useRouter()` and `Link` set `preventScrollReset` whenever the target is not a page change, or the caller passes `scroll: false`; Back restores. `invite-form.tsx`, `reset-password-form.tsx` and `github-section.tsx` pass `window.history.state` to `replaceState` instead of `null`.
- **Session gate.** `safeNext` keeps answering a path without `/console`, which `replace` takes as is; the gate builds `?next=` from the router's own location (`usePathname()` and `useSearch()`, with `/console` added), never `window.location`: the router writes the address before it renders, so a render in between would pair the next page's query with this page's path (found while building; `currentNext()` is gone). `isOpenPath`, `isDevicePath` and `isEntryPath` read `usePathname()`, which is without `/console` as before.

### Theme

`src/shell/theme.tsx` exports `ThemeProvider` and `useTheme()` returning `{ theme, setTheme, resolvedTheme }`. It reads `orvano-theme` (`system`, `light`, `dark`; anything else is `system`), follows `matchMedia("(prefers-color-scheme: dark)")` live while on System, writes `data-theme` and `color-scheme` on `<html>`, and while switching adds a style that turns off transitions for one frame (next-themes' `disableTransitionOnChange`). The inline script stays the source of the first paint.

### Sidebar

- **State.** `src/shell/sidebar-state.ts` holds a small store read with `useSyncExternalStore`: the width class from `matchMedia("(min-width: 1280px)")` and `matchMedia("(min-width: 768px)")`, the stored choice, and the sheet's open flag. The page kind comes from `usePage().panel`. Docked state = the stored choice for the kind, else the default (plain expanded, panel collapsed), at 1280 px and wider; the rail from 768 to 1279 px; hidden below 768 px. Everything is known on the first render, so the first paint is right.
- **Component.** shadcn's `sidebar` added with the CLI, then: no `sidebar_state` cookie, no keyboard handler of its own (the shell owns ⌘B with the field rule), `--sidebar-width: 15rem`, `--sidebar-width-icon: 3.5rem`, width transition `duration-150 ease-out` only while the root carries `data-animating` (set by the toggle, removed on `transitionend` or after 200 ms), and its mobile sheet unused: the docked sidebar is `hidden md:flex`, and the existing `NavDrawer` sheet (240 px, from the left, title `Navigation`, a hidden description) serves both the 768 to 1279 px sheet and the drawer, opened by the one toggle. `SidebarProvider` is controlled (`open`, `onOpenChange`) from the store. Token mapping in `globals.css` stays.
- **Items.** `NavLinks` renders `SidebarMenuButton`s from `nav.ts`; it filters `minRole` as today and `stub` items unless `import.meta.env.DEV`. The AI item's label becomes `Approvals`; its badge uses the query the top bar badge uses (`approval.count_pending`).
- **Transitions.** A move between page kinds at 1280 px and wider applies the other kind's state at once (no animation). A sheet open at 768 to 1279 px stays open when the window crosses 768 px (it is the same sheet) and closes when it crosses 1280 px. A stored JSON that does not parse is treated as `{}` and rewritten whole on the next toggle; a field with an unknown value means that kind's default. Entry pages, the kit and the not found page render no sidebar and no toggle; their top bar (or the entry frame) is unchanged.
- **Landmarks.** The docked navigation and the sheet's navigation share the name (`Project` or `Instance`) but never coexist for assistive technology: the sheet is modal, so Radix hides the rest of the page while it is open, and it is unmounted when closed. The toggle's `aria-controls` names the docked navigation at 1280 px and wider and the sheet's content only while it is open (no attribute otherwise).
- **Shortcut.** One `keydown` listener on `window` in the shell: `(metaKey || ctrlKey) && !altKey && !shiftKey && key` is `b` or `B`, and the target is not a field, `contenteditable` or inside `[role="dialog"]`; it calls `preventDefault()` and toggles. The platform label comes from `navigator.userAgentData?.platform ?? navigator.platform` matching `/mac|iphone|ipad/i`.

### Secondary panels and Settings

- **Slot.** The console frame reads `usePage().panel` and renders `<SecondaryPanel kind>` between the sidebar and `main` under the AC-21 conditions: `flex w-56 shrink-0 flex-col sticky top-(--top-bar-height) h-[calc(100svh-var(--top-bar-height))]` (the top bar sets `--top-bar-height: 3rem` on the shell root and uses it for its own height) overflow-y-auto border-r border-border bg-surface-subtle`. A registry maps each kind to `TablePanel`, `BucketPanel`, `FunctionPanel` and `SettingsPanel`; each renders as `<nav aria-label="Tables">` (`Buckets`, `Functions`, `Settings`). The `-m-6` frames and the panels' `max-h-64` stacking go; the area frames keep their status and alert regions inside `main`.
- **Picker.** Each area frame renders `<PanelPicker kind>` first inside `main`, `lg:hidden`: a secondary button whose text is `{Noun}: {name}` from the address (`?table=`, `?bucket=`, `?function=`, or the Settings page's title) or the plural noun when nothing is chosen. It is a `SheetTrigger` for a left sheet (title the plural noun, a hidden description) holding the same panel component; the sheet closes on a location change.
- **Settings.** `src/project-settings/settings-page.tsx` splits into one page component per section, each in `PageHeader` with the section title and its existing description. Page list entries: `settings` (General, title `Settings`), `settingsPlatforms` (`Platforms`), `settingsApiKeys` (`API keys`), `settingsAgentTokens` (`Agent tokens`), `settingsSigningKeys` (`Signing keys`), `settingsMembers` (`Project members`), `settingsDelete` (`Delete project`), all with `panel: "settings"`. `SettingsPanel` lists them in that order, Delete project only for admins. Any link elsewhere that pointed at a Settings section moves to its page.

### Stub pages

The `overview` and `sites` routes render `StubPage` under `import.meta.env.DEV` and a `StubRedirect` otherwise, which renders `<Navigate replace to={projectHref(pages.database.path, id)} />` inside the guard.

### Project switcher

`src/shell/project-switcher.tsx`: a `Popover` with a cmdk `Command` (the existing `command.tsx` and `popover.tsx`). Items come from `useAllProjects()`, filtered by cmdk on name and ID. Choosing one calls `push(projectHref(serviceNav[page.area].route, id))`. `New project` opens `NewProjectDialog` controlled from the top bar, which returns focus to the switcher button when it closes. The top bar keeps the instance address and the separators.

### Shared patterns (pull request 3)

- `src/components/section-nav.tsx` (`items`, `label`, `isCurrent`), used by `auth-tabs.tsx`, `table-page.tsx`, `bucket-page.tsx`, `function-page.tsx` and `email-page.tsx`, which drop their own strips. The `More` menu is a `DropdownMenu` of links for tabs whose box lies past the visible edge (measured with an `IntersectionObserver`).
- `src/lib/time.ts` (`formatWhen(date, now)`, `formatExact(date)`, `useNow()` on one 60 second interval shared through `useSyncExternalStore`) and `src/components/when.tsx`. The tooltip trigger is focusable only inside tables.
- `src/components/states/`: `Loading`, `TableSkeleton` (delay 300 ms, `bg-surface-subtle`, no shimmer under reduced motion), `LoadError` (absorbs `LoadFailed` from `members-table.tsx`), `EmptyState` (moved from `src/components/empty-state.tsx`) and `EmptyLine`.
- `src/components/page.tsx` (`width: "full" | "form"`) replaces the 21 `max-w-7xl` wrappers; `DialogContent` gains `size`.
- Playwright tests that read a shown time fix the clock with `page.clock.setFixedTime` so relative text is stable.

### API surface

No endpoint changes. The HTTP surface of `/console` is spec 0003's table with one row changed:

| Case | Method | Response | `Cache-Control` |
|---|---|---|---|
| `/console/assets/{file}` | GET, HEAD | 200, the file | `public, max-age=31536000, immutable` |

### Value sourcing

| Action | Value produced or displayed | Source |
|---|---|---|
| Build | The list of page HTML files and their titles | `src/router/pages.ts` |
| Any page | `document.title` | The matched route's `handle.title` (the page list entry) |
| Announcer | The text announced | The same title |
| Focus move | The element focused | The first `h1` in `main#main`, else `main#main` |
| Scroll | Top or restored position | React Router's scroll restoration, keyed by history entry; `preventScrollReset` from the caller |
| First paint theme | `data-theme` | `localStorage["orvano-theme"]`, else `prefers-color-scheme` |
| Sidebar | Docked state | Width (`matchMedia` at 768 and 1280 px), page kind (`handle.panel`), `localStorage["orvano:sidebar"]`, defaults in AC-14 |
| Sidebar | Which items show | `nav.ts`, the role (`useRole()`), `stub` and `import.meta.env.DEV` |
| Sidebar | Approvals count | `approval.count_pending` for the current project |
| Toggle tooltip | `⌘B` or `Ctrl+B` | The platform from `navigator` |
| Switcher | The projects | `useAllProjects()` |
| Switcher | Where it lands | `serviceNav[handle.area].route` plus `project`, nothing else |
| Panel | Which panel | `handle.panel` |
| Picker | Its label | `?table=`, `?bucket=`, `?function=` or the Settings page title |
| Stub routes | Where they go | The same project's `/project/database/` |
| `<When>` | Relative or absolute text | The value, `useNow()` (`Date.now()` every 60 seconds), the browser's locale |
| Dev proxy | The API address | `ORVANO_API_URL`, set by the AppHost |
| Dev server | The port | `PORT`, set by the AppHost, else 5173 |

### Key invariants

- The console talks to Orvano only through the SDK (`management` and `transport.ts`), as before.
- Every page has one entry in `pages.ts`, and its route and its HTML copy are generated from that entry; a page key without a component fails the type check.
- No code outside `src/router/` imports from `react-router`; components use `src/router/navigation.ts` (lint enforced).
- Colours only through tokens, and `lint` still checks it.
- The `/console` branch never changes a response outside `/console`.
- `orvano:sidebar` is the only new browser storage, and it holds no data from the server.

### Security model

Unchanged: every page but the entry pages needs a session through `SessionGate`; the CSRF header rides on every mutating call through `transport.ts`; `safeNext` accepts only paths under `/console/`. The inline theme script is static, so a future `script-src` hash (feature 99) stays valid across releases, which the Next.js export could not offer. The dev proxy exists only in the dev server.

### Configuration required

- `PORT` and `ORVANO_API_URL`: read by the Vite dev server instead of `next dev`, set by the AppHost as today. No new setting.

### Critical test scenarios

- Happy path: the Compose stack serves `/console/`, a reload on `/console/project/logs/?project=…` shows Logs with title `Logs · Orvano`, and clicking through five pages keeps the window marker, verifies **AC-1**, **AC-2**, **AC-3**, **AC-4**
- Screen reader: a click on a sidebar link announces the new title and focuses its `h1`; a filter change on Logs does neither and keeps the scroll position, verifies **AC-5**, **AC-6**, **AC-7**
- Stale tab: a route whose chunk fails to load shows the Reload page, verifies **AC-3**
- Page list: every path in `pages.ts` answers 200 from `serve-export.mjs` with its own title, and `/console/project/logs/x` answers 404, verifies **AC-1**, **AC-2**
- Scroll: scroll down Audit log, open Members, go Back; the position returns, verifies **AC-7**
- Theme: OS dark with Light chosen paints light on reload, and no script warning shows, verifies **AC-8**
- Dev loop: the AppHost dev server signs in and opens a realtime socket through the proxy, verifies **AC-9**
- Sidebar: at 1440 px Logs is expanded and Database is the rail; toggling on Database survives a reload on Storage and leaves Logs expanded; at 1024 px the toggle opens the sheet and stores nothing; ⌘B inside the SQL editor types instead, verifies **AC-14** to **AC-17**
- Switcher: from a table's Schema tab, switching lands on the other project's Database landing with only `project`, verifies **AC-20**
- Panels: at 1440 px the skip link focus lands in `main` after the Tables panel; at 390 px the picker opens the Tables sheet and focus returns, verifies **AC-21**, **AC-22**
- Failure case: a missing project ID still returns to `/console/` without a history entry; an unknown path answers `404` with the not found page, verifies **AC-2**, **AC-13**
- Auth (Beta): a signed out deep link goes to sign in and back through `safeNext` (`?next=/console/project/logs/?project=…` lands on `/project/logs/?project=…`); `?next=//evil.example` lands on Projects; every mutating call carries `Orvano-Csrf`; the invite, device and authorize pages keep their signed in and signed out rules, verifies **AC-13**
- Accessibility: axe passes in both themes on the new states, verifies **AC-29**

## Build plan

Ordered as a tracer bullet: the first slice proves the whole path (Vite build, per page HTML, host, image, smoke) with the shell and one page; then all pages move; then parity; then the shell and the shared patterns thicken in their own pull requests. Each pull request merges, with CI green, before the next starts.

**Pull request 1: the migration** (`feat(console): move the console to Vite`)

1. The thread: add Vite, the React and Tailwind plugins, `index.html`, `main.tsx`, `pages.ts`, `routes.tsx` with the root, console frame and Projects routes, and the page plugin; switch the host's immutable prefix to `/assets/`, update `ConsoleFilesTests`, `serve-export.mjs` and its spec, the Dockerfile and the smoke test, satisfies **AC-1**, **AC-2**, **AC-12**
2. Every page: `navigation.ts`, move each `page.tsx` into its feature folder as a lazy route, the layout routes, the not found route; replace `next/link` and `next/navigation` imports; delete `src/app/`, `next.config.ts`, `next-env.d.ts` and the Next packages, satisfies **AC-1**, **AC-3**, **AC-11**
3. Parity: `page-effects.tsx` (title, announcer, focus, trailing slash, scroll restoration), `h1` `tabIndex`, the theme provider and script, satisfies **AC-4** to **AC-8**
4. Tooling and dev loop: ESLint flat config, `tsconfig.json`, `typecheck`, the dev proxy and port, the AppHost comments, `components.json`, satisfies **AC-9**, **AC-10**, **AC-12**
5. Tests: run the whole suite and fix what named Next.js; add `navigation.spec.ts` cases for announcer, focus, scroll and the slash fix, and the Beta tests for the session gate, CSRF, `safeNext` and the entry pages; amend specs 0001 and 0003 and the AGENTS.md files, satisfies **AC-13**, **AC-29**

**Pull request 2: the shell** (`feat(console): labelled sidebar, project switcher and panel column`)

6. Sidebar: add shadcn `sidebar`, the state store, the toggle and shortcut, the item changes, the memory and motion rules; update the design system README "App shell" line, satisfies **AC-14** to **AC-18**
7. Panels: the panel slot, the four panels as `nav` landmarks, the pickers, the Settings pages, the header wrapping, satisfies **AC-21** to **AC-24**
8. Switcher and placeholders: `ProjectSwitcher`, stub filtering and redirects, Database as the project landing, satisfies **AC-19**, **AC-20**
9. Tests: `sidebar.spec.ts` (defaults at 1440, 1024 and 390, toggle, memory per kind, resize crossing, ⌘B in a field), `switcher.spec.ts`, panel and picker tests, `project-settings.spec.ts` on the new routes, updated `shell.spec.ts` and `drawer.spec.ts`, axe on the new states, satisfies **AC-14** to **AC-24**, **AC-29**

**Pull request 3: shared patterns** (`feat(console): one tab strip, one time format and shared states`)

10. `SectionNav` in the five areas, the Logs toggle group, satisfies **AC-25**
11. `time.ts` and `<When>` across every date, tests on a fixed clock, satisfies **AC-26**
12. The state components across every page and panel, the conventions line in `console/AGENTS.md`, satisfies **AC-27**
13. `Page` widths and dialog sizes, satisfies **AC-28**
14. Axe and keyboard pass over the changed pages; close the scope row, satisfies **AC-29**

## Migration plan

**Strategy**: one cut over per pull request, no feature flag. The console is a static bundle inside the `orvano` image with no data of its own, so the old and new console never need to run side by side; the full Playwright suite is the safety net.
**Phases**:
1. Pull request 1 replaces Next.js with no visible change beyond the announcer and focus.
2. Pull request 2 changes the shell.
3. Pull request 3 changes shared patterns.
**Rollback**: revert the pull request; the host change in pull request 1 (the `/assets/` prefix) reverts with it. An open browser tab after an upgrade asks for old chunk files; the root error page offers the reload.
**Risks**: a page that relied on Next.js behaviour the suite does not cover (scroll on a query change, `Suspense` timing); a test helper that waited on Next.js internals. Both show up in the suite or in `/check verify` against a running Orvano.

## Consequences

**Positive**:
- One fewer framework: no Next.js, no `next-themes`, no Turbopack loader rule, no `next dev` edits to `AGENTS.md`, and a dev server that starts in well under a second.
- `orvano`'s rules barely change, and each page still has its title in its HTML.
- The theme script is static, so a hash based script policy becomes possible.
- Navigation is labelled where there is room, projects switch in place, panels stay in view, and the skip link lands on the content.
- Later console features (79, 86, 88, 89) build once, on the new shell and shared patterns.

**Negative / tradeoffs**:
- Nothing renders before JavaScript runs: the first visit shows a blank page until the main bundle loads (the prerendered rail is gone). The bundle is served from the same host with long caching, so later loads are fast.
- The page list in `pages.ts` must stay in step with the routes; the type check and the build catch a missing page, but a contributor learns one more file.
- The navigation adapter keeps Next.js shaped hooks (`useRouter().push`) on React Router; it keeps the diff small but is a local convention to learn.
- Three pull requests touch nearly every console file, so no other console feature can run until the last merges.
- The rail plus panel layout at 768 to 1023 px hides the panel behind a picker, one more click there.
- Hiding stubs only in builds means the end to end suite, which runs on the build, no longer sees the stub pages; the stub component is trivial and goes when its page ships.

**Neutral**:
- Project addresses keep `?project=`; a path segment is now possible but is not part of this feature.
- `Suspense` around search parameter readers stays where it is; it is harmless.
- `examples/next` and the docs site keep Next.js and Astro; they are not part of this.

## Follow-up

- [ ] A secondary panel that collapses itself (research report, open question 5), after usage feedback.
- [ ] Cross project approvals on instance pages, which needs an instance level count endpoint (research report, open question 7).
- [ ] Filter bars as one 32 px toolbar with chips and "More filters" (research report, finding 10), on Logs and Auth Users.
- [ ] Move New table, Edit column and Add webhook into a 640 px right sheet (research report, finding 11).
- [ ] An enabled Save that validates, or helper text, instead of a disabled primary (research report, finding 13).
- [x] Add ⌘B to the command palette when feature 88 builds it (spec 0088, "Toggle sidebar").
- [ ] Feature 99: hash the inline theme script in the console's `script-src`.
- [ ] Feature 86: switch the project landing from Database back to Overview, and drop its `stub` flag.
- [ ] Split the console's main chunk (about 880 KB, 250 KB gzipped) by area, so a first visit loads less.
