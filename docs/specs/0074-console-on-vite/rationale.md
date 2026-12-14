# 0074. Console on Vite: rationale

## Context

The console (`console/`, about 48 pages, React 19, Tailwind 4, shadcn/ui, TanStack Query) is a Next.js 16 static export that `orvano` serves from files at `/console` (spec 0003). It uses almost nothing of Next.js: no server rendering, no server components that fetch, no route handlers, no middleware. Its Next.js surface is `next/link` (about 50 imports), `next/navigation` (`useRouter`, `usePathname`, `useSearchParams`, about 47 imports), `metadata.title` on each page, a dev time rewrite of `/v1` and the agent sign in paths, and `transpilePackages` for the SDK packages, which export TypeScript source. The owner decided the console should move to Vite: it is lighter, and the dashboard needs no server rendering and no search indexing.

Next.js still does four things silently that the console relies on: it announces route changes to screen readers, resets scroll on navigation, sets titles from `metadata`, and prerenders the shell so the right rail is in the first paint. It also writes one HTML file and one route data `.txt` file per page, which the host's file rules, its tests, the smoke test and the test server all assume (`/_next/static/` caching, the `index.txt` check).

The research report `docs/reviews/2026-12-14-console-ux-research.md` audited the shell with 73 screenshots and found the weak points in navigation and layout: an icon only rail that never expands, every way into a project landing on a placeholder, no project switcher, secondary panels that stack above the content below 1024 px and scroll away, and shared patterns copied page by page (five tab strips, about 25 date formatters, mixed loading and empty states). The owner accepted every recommendation, with the sidebar rules stated exactly (240 px labelled at 1280 px and wider on pages without a panel, the 56 px rail on panel pages and from 768 to 1279 px, one toggle with ⌘B, memory per page kind in `orvano:sidebar`, no hover expand, built on shadcn's Sidebar).

The move touches nearly every console file, so it runs before the remaining console features (79, 86, 88, 89) and alone. The decisions the spec must settle are the router, how the host serves a single page app under `/console`, the dev proxy, the base path, how the SDK source compiles, the CSS plugin, lint and typecheck without the Next config, page titles, the theme on first paint, CI, and how to split the delivery.

## Options considered

### Router

#### Option 1: React Router 8 in data mode

`createBrowserRouter` with a route table, layout routes with `Outlet`, `lazy` per page, `handle` for static per route data (title, panel flag), `basename: "/console"`, and the built in `ScrollRestoration`.

**Pros**:
- String addresses with query strings work as they do today (`to={projectHref(...)}`), so about 100 call sites change their import and little else.
- `handle` carries the page title and the panel flag the shell needs before paint; `useMatches` reads it.
- `ScrollRestoration` with `preventScrollReset` reproduces Next.js's scroll rule, including today's `scroll={false}` marks.
- `lazy` routes finish loading before the move commits, so no half drawn page shows.
- Long lived, widely known, small API.

**Cons**:
- Search parameters are untyped strings; the console keeps its own Zod parsing of the address (it already does).
- No route announcer of its own; the console builds one (it must with any router).
- The major version moves often (8 now), so upgrades need reading release notes.

#### Option 2: TanStack Router

Typed routes and typed, validated search parameters, `staticData` per route, scroll restoration, file based routing through a Vite plugin.

**Pros**:
- Search parameters typed and validated per route, which suits a console that keeps filters in the address.
- `staticData` fits the panel flag.
- Same family as TanStack Query, already in use.

**Cons**:
- Links and moves take a route and a search object, not a string; every `projectHref` call site and every hand built query string changes shape, and each page's address parsing moves into `validateSearch`. The migration diff grows from imports to logic, which is where regressions hide.
- File based routing brings a generated route tree and its own folder rules on top of folder by feature.
- Heavier than the console needs for about 50 static paths.

#### Option 3: Keep the Next.js static export

**Pros**:
- No migration risk; the four free behaviours stay.

**Cons**:
- The owner decided against it: the toolchain is heavier than a dashboard with no server rendering needs, and Next.js rewrites `console/AGENTS.md` on every `next dev` run.

### Serving the app under `/console`

#### Option A: one HTML file per page, written by the build

A small Vite plugin copies `index.html` to `<path>/index.html` for every page in a data only page list, with each page's `<title>`, plus `404.html`.

**Pros**:
- The host keeps spec 0003's table: the slash redirect, the honest `404` for unknown paths, `no-cache` HTML. Only the immutable prefix changes.
- Each page has its title before JavaScript runs, which the smoke test and history menus use.
- The test server mirrors it unchanged.

**Cons**:
- A page list that must stay in step with the routes (a type check enforces it).
- About 50 small copies of the same HTML in the image.

#### Option B: a fallback in `ConsoleFiles`

Any path under `/console/` with no file answers `index.html` with `200`.

**Pros**:
- No page list at build time; any route works.

**Cons**:
- Unknown paths answer `200`, breaking spec 0003 AC-2 and the smoke test, unless the host learns the route list, which couples the server to the console's routes.
- The slash redirect rule changes, since there is no folder to test for.
- Every page shares one title until JavaScript runs.

#### Option C: hash routing (`/console/#/project/…`)

**Pros**:
- No host change at all.

**Cons**:
- Changes every address users and other features already link to (invite, reset, device and authorize links from the server, `Open in Logs`), and the URL fragment is already used by the unsubscribe and authorize pages.

### Delivery

#### Option I: three pull requests in order (migration, shell, shared patterns)

**Pros**:
- The migration lands with no intended visible change, so any difference the suite finds is a regression, not a design change.
- Each review is about one kind of change; each keeps CI green; a revert is narrow.

**Cons**:
- Three rounds of CI and review; later console features wait for all three.

#### Option II: one pull request

**Pros**:
- One review, one CI run.

**Cons**:
- Moves and redesigns mix in one diff of nearly every console file; a regression has no clear cause.

## Rationale

**React Router over TanStack Router.** The console's addresses are plain strings with query parameters built by helpers (`projectHref`, `filtersQuery`, the Rows tab's `filter` and `sort`), and spec 0003 settled `?project=` for good reasons. React Router accepts those strings as they are, so the migration stays mechanical: one adapter (`src/router/navigation.ts`) keeps `useRouter().push`, `usePathname` and `useSearchParams` with today's shapes, and the logic inside 48 pages does not move. TanStack Router's typed search would be valuable for a new app, but here it would turn an import swap into a rewrite of every page's address handling, in the same pull request as a framework change, which is the riskiest place to put it. Its runner up position stands if the console later wants typed addresses page by page.

**Per page HTML over a host fallback.** The host's rules are a contract shared by `ConsoleFilesTests`, `serve-export.mjs`, the smoke test and three specs. Writing one HTML copy per page keeps that contract whole, keeps unknown paths at `404`, and gives every page its title before JavaScript, at the cost of a data only page list that the type check ties to the routes. That list also removes the duplicate titles between pages and `nav.ts`. A fallback would be simpler at build time but would make unknown paths answer `200` or teach the server the console's routes. Caddy and Compose need nothing either way, because Caddy already forwards everything to `orvano`.

**Keep `out/` and the dev ports.** Vite writes to `console/out`, so `Console:RootPath`, the Dockerfile copy, the AppHost and the docs stay true. The dev server reads `PORT` and `ORVANO_API_URL` like `next dev` did, and proxies the same four prefixes, now with WebSocket upgrades for realtime, which the Next.js rewrite never carried.

**SDK from source.** Vite does not pre bundle linked workspace packages, and it transforms TypeScript in any file outside `node_modules`, so the SDK packages' `exports` pointing at `src/index.ts` work with no setting; `transpilePackages` has no successor to add.

**Own theme provider.** next-themes injects its script through React, which React 19 never runs in a client rendered tree and reports as a warning. The console already has its own inline script for the first paint, so the provider is a small hook over the same storage key, and one dependency named after Next.js goes.

**ESLint without the Next config.** The Next config was mostly the React, hooks, `jsx-a11y` and TypeScript plugins with Next rules on top. Keeping every rule it turned on, minus `@next/next`, holds the same bar without new findings to fix during a migration; the restricted import rule stops Next.js imports from coming back.

**Sidebar and shell.** The behaviour is the owner's, from the report; the spec only turns it into a state machine whose inputs are all known before the first paint (width by `matchMedia`, page kind by the route's `handle`, the stored choice by `localStorage`), which replaces the guarantee the prerendered rail gave. The 768 to 1279 px sheet reuses the existing drawer rather than shadcn's own mobile sheet, because shadcn switches to its sheet only below 768 px and would hide the rail. The shell owns ⌘B because shadcn's handler does not skip fields.

**Three pull requests.** A framework move should be judged by "nothing changed", and the shell and pattern work by "this changed as designed". Splitting them makes each review answerable and each failure attributable, which matters more than saving two CI rounds.

### What stays out

The owner listed a self collapsing secondary panel and cross project approvals as later work. Of the optional findings, labels and icons (finding 12), page widths (finding 9) and dialog sizes (finding 11, the `size` prop) are cheap and ride along; compact filter bars (finding 10), moving long forms into sheets (finding 11) and the disabled Save (finding 13) are follow ups, because each changes a page's interaction and deserves its own review.

### Cross check

A read only review on another model (2026-12-14) found 14 gaps and 10 risks. Applied: one *page change* rule (path or `project`, any committed move, the hash ignored) drives the announcer, focus and scroll, so a filter change keeps its scroll where React Router alone would reset it; the switcher's focus follows that rule; `replaceState` keeps the router's history state; the panel mounts only at 1024 px and wider and only once the project has loaded; stub addresses use a `Navigate` inside the guard; lazy routes get a root error page that offers a reload when a chunk from an older build is gone; routes are generated from the page list so a path cannot drift; ESLint keeps exactly the rule set the Next config had on (the React Compiler hook rules included) instead of adding `@eslint/js` recommended; the dev server allows any local host name; the sidebar transitions, landmark names and `aria-controls` target are spelled out; and the first paint shows a static loading line. Declined: generating focus handling per route (one rule is simpler) and a pending indicator for moves (chunks come from the same host).

