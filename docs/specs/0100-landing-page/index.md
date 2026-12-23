# 0100. Landing page: one static page at `/`, its commands read from the docs pages at build time

**Date**: 2026-12-22
**Status**: Accepted

## Summary

`orvano.dev` gets one landing page at `/`, on the same static site as the docs. It says what Orvano is, how to install it and how to connect a coding agent, in the design system's look. It replaces the redirect that sent `/` to `/docs/`.

The page never holds its own copy of a command. The build reads each command from the docs page that owns it and stops when it cannot find it, and a browser test compares the two built pages. The page says plainly what is not true yet: there is no public release, and the install command does not work until there is one.

## Requirements

**User stories**:

- As a developer who has never heard of Orvano, I want to learn in one screen what it is and who it is for, so that I can decide whether to read on.
- As a developer ready to try it, I want the install command, what my server needs and an honest word on whether it works today, so that I lose no time on a command that cannot run.
- As a developer who works with a coding agent, I want the exact setup for my editor and to know what the agent may not do alone, so that I can trust it with a backend.
- As a maintainer, I want CI to fail when the page and the docs disagree, so that the front door never lies.

**Acceptance criteria**:

*Address and content*

- **AC-1** (address): the build writes the landing page to `dist/index.html` with status `200` and no redirect, and the docs stay at `/docs/`. The page holds the sections of *Page content* in that order, with exactly one `h1`, one `h2` per section after the hero, and no skipped heading level.
- **AC-2** (what it is): the hero says "The AI native backend you host yourself", names what Orvano gives an app, and shows the *Example session* table labelled as an example. The services section lists the eight services of *Page content*, each with one sentence and a link to its docs page.
- **AC-3** (install): the install section shows the install command, what the server needs, and links to `/docs/start/install/`.
- **AC-4** (agent): the agent section shows the setup for Claude Code, Cursor and VS Code from `/docs/start/mcp-oauth/`, says what an agent cannot do alone, and links to the other ways to connect (*Page content*).
- **AC-5** (nothing untrue): the page says Orvano is pre alpha and that the public beta is not out, and says beside the install command that it does not work yet. It holds no customer, quote, logo of another company, benchmark, count of users or date. Every sentence about a service is backed by the docs pages in its *Backed by* column, and a test finds the named words on those pages.

*Commands stay true*

- **AC-6** (one source): the install command and the three agent setups are read at build time from the docs pages (*Docs snippets*). No landing file holds their text. A missing page, a missing or repeated heading, a missing code block, or a block that does not start as expected fails the build with a message that names the page and the heading.
- **AC-7** (drift test): a Playwright test reads the built landing page and the built docs pages and fails when a command on the landing page is not the text of a code block on the docs page it names, when the server needs differ from the install page's, when the next step under a setup is not the docs page's own sentence, when a settings file named on a block's label is not on the docs page, or when exactly one of these is true: the landing page holds the note marked `data-not-live`, and the install page's text holds "Until get.orvano.dev is live".
- **AC-8** (links): a test follows every link on the page that stays on the site and fails when the page or its `#` anchor does not exist in the build.

*Look, access and weight*

- **AC-9** (look): colours, spacing, radii and fonts come only from the design tokens; `lint`'s colour check covers the new files. The page has one primary button (`.button.primary`); the 10px mark in the header is the only other solid `brand` fill. The one size outside the type scale is the hero title (*Look*).
- **AC-10** (themes): the page follows the OS theme, offers Auto, Dark and Light, and shares the docs site's choice in both directions. On Auto it follows a change of the OS theme while open. After the browser's Back button the page and the select both show the choice made last. With JavaScript off it is dark, as the docs are (spec 0004, AC-4): the built HTML carries `data-theme="dark"`. `color-scheme` follows the theme, so the select and the scrollbars match.
- **AC-11** (access): axe finds no WCAG 2.2 A or AA violation in light and dark, at 1280 by 800 and at 375 by 812. There is a skip link, every control has a visible 2px `brand` focus ring, every pointer target outside a sentence is at least 24 by 24 pixels (WCAG 2.5.8 exempts links in a sentence), and nothing moves on its own.
- **AC-12** (phone): from 320px wide up the page itself never scrolls sideways; a long command wraps inside its block, so no part of it is out of sight, and the copy button still copies it as the docs write it.
- **AC-13** (fast): the page asks for nothing from another origin, holds at most 4 KB of inline JavaScript, and loads no script file of its own. The one script file on it is Astro's link prefetch (under 3 KB, shared with the docs), which Starlight turns on for the whole site and which makes the first docs page open faster. Its HTML and CSS together are at most 60 KB before compression. Apart from fonts and the favicon it loads no image. Every word and every command is readable with JavaScript off; only the copy buttons and the theme choice need it, and both are hidden without it.

*Machines*

- **AC-14** (metadata): the head holds the title, description, canonical address, Open Graph and Twitter tags of *Metadata*. The social preview is a 1200 by 630 PNG on the site itself, and its address is absolute. The sitemap lists `https://orvano.dev/`.
- **AC-15** (spec 0085 unchanged): `tests/llms.spec.ts` passes unchanged, no `.md` file is written for the landing page, `llms.txt` lists no link to `/` itself, and the landing page links to `/llms.txt`.

## Decision

**Chosen option**: a hand written Astro page at `website/src/pages/index.astro` with its own small stylesheet over the design tokens, outside Starlight's page shell, whose commands are read from the docs pages at build time.

- **Page**: plain Astro components and CSS, no UI framework, no Starlight components. Starlight's CSS and scripts are not on the page.
- **Commands**: read from the MDX source by heading and language, never typed again.
- **Social preview**: one committed PNG, rendered by a script from the design tokens.

**Implementation skills**: `playwright-best-practices` (`.claude/skills/playwright-best-practices/`) for the tests.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

**Data model sketch**: no database and no server change. The inputs are files:

| Input | Owner | Read by |
|---|---|---|
| `src/content/docs/docs/start/install.mdx`, `start/mcp-oauth.mdx` | the docs pages | `src/landing/snippets.ts` at build time |
| `src/landing/content.ts` (new): the services, the example session, the metadata, the server needs and the status text | the landing page | the page's components, the tests |
| `src/styles/tokens.css` | the design system | `src/landing/landing.css`, the social preview script |

**Files** (all under `website/`):

| File | Holds |
|---|---|
| `src/pages/index.astro` | the page: head, header, sections, footer |
| `src/landing/content.ts` | typed copy that repeats (services, session rows, metadata); one off sentences stay in the page |
| `src/landing/docsFence.ts` | `docsFence(markdown, pick)`: a pure function that returns one fenced block's text |
| `src/landing/snippets.ts` | the four snippets of *Docs snippets*, read from the raw MDX through `import.meta.glob` |
| `src/landing/Command.astro` | a command block with its copy button |
| `src/landing/icons.ts` | the eight Lucide icons of the design system as inline SVG markup, with Lucide's ISC notice (no new dependency) |
| `src/landing/landing.css` | the page's styles, tokens only |
| `scripts/docs-fence.test.mjs` | `node:test` cases for `docsFence` |
| `scripts/social-card.mjs`, `public/social-card.png` | the social preview and the script that renders it (`pnpm --filter @orvano/website social-card`) |
| `tests/landing.spec.ts` | the Playwright and axe tests |

Changed by this feature: `astro.config.mjs` (the redirect and its comment go), `package.json` (the `social-card` script), `tests/docs.spec.ts` (the redirect test goes), `website/README.md`, the root `README.md` row for `website/`, the design system README (*Typography*), an amendment line in spec 0004 (AC-1's redirect), and `/sync`'s lines in `website/AGENTS.md`.

**Page content** (in order; the exact words may be polished in the build, the facts may not):

1. **Header**: the mark and "Orvano" (`/`), links to Docs (`/docs/`) and GitHub, and the theme select.
2. **Hero**: a status line, "Pre alpha. The public beta is not out yet."; the `h1`; one paragraph naming the eight services, one server, and that coding agents build on it through MCP; "Read the docs" (`/docs/`, the page's one primary button) and "View the source" (GitHub, secondary); beside it the *Example session*.
3. **What you get**: the eight services with their Lucide icons (the set in the design system README), then where the data lives (tables and users in PostgreSQL, files on the server's disk or in an S3 compatible bucket) and one line naming the SDKs (TypeScript with Next.js helpers, Dart with Flutter, C#) and the `orvano` CLI, each linked. The line never says every SDK reaches every service: they hold no Sites or Webhooks calls, and C# has no realtime client.

| Service | Sentence | Links to | Backed by (under `/docs/`) |
|---|---|---|---|
| Database | Postgres tables with row level security, and migrations you read before they run. | `/docs/database/tables-and-migrations/` | `database/permissions`, `database/tables-and-migrations` |
| Auth | Email and password, magic links, six digit codes, and Google and Apple sign in. | `/docs/start/password-sign-in/` | `start/password-sign-in`, `start/passwordless-sign-in`, `start/google-and-apple-sign-in` |
| Storage | Buckets with their own rules, resumable uploads, signed links and resized images. | `/docs/storage/buckets-files/` | `storage/permissions`, `storage/resumable-uploads`, `storage/transforms` |
| Realtime | Row and file events, checked against the same read rules as the API, plus presence and broadcast. | `/docs/realtime/` | `realtime/index`, `realtime/presence-broadcast` |
| Functions | Node.js, Dart and .NET code in a sandbox, run by a request, an event or a schedule. | `/docs/functions/calling-functions/` | `functions/runtimes-and-builds`, `functions/calling-functions`, `functions/triggers` |
| Sites | Static sites and Next.js apps, with preview addresses, rollback and your own domains. | `/docs/sites/static-sites/` | `sites/static-sites`, `sites/nextjs`, `sites/custom-domains` |
| Email | Templates, topics and scheduled sends to your users, through your own SMTP server. | `/docs/email/sending/` | `email/sending`, `email/templates`, `email/topics`, `email/scheduling` |
| Webhooks | Signed events to your own endpoints, with retries, a delivery log and replay. | `/docs/webhooks/` | `webhooks/index` |

   The SDK line links to `/docs/sdks/typescript/`, `/docs/sdks/nextjs/`, `/docs/sdks/dart/`, `/docs/sdks/flutter/`, `/docs/sdks/csharp/` and `/docs/cli/quickstart/`.

4. **Install** (`id="install"`): the install command; beside or under it the note "This command does not work yet. The release it installs has not shipped. Until then, run Orvano from source." (the last words link to the README's `#try-it-from-source`); what the command does in one sentence (sets up Docker, the CLI, your settings and an admin account); what you need: "2 vCPUs, 4 GB of memory and 10 GB of free disk", Ubuntu 24.04 or Debian 12, ports 80 and 443, a domain or `localhost`; a link to `/docs/start/install/`.
5. **Connect an agent** (`id="agents"`): one sentence (your Orvano server runs an MCP server at `/mcp`; the agent opens your browser, you pick the project and what it may do); the three setups, each under its editor's name in a `<details>` element (a native fold) sharing one `name`, with Claude Code open, each block labelled with where it goes ("Terminal", `.cursor/mcp.json`, `.vscode/mcp.json`) and followed by the docs page's own next step (Claude Code: run `/mcp` and pick `orvano` to sign in); the note that `https://orvano.example.com` stands for your own server; then what keeps a person in charge:
   - It works in one project, with the scopes you pick, until its token expires or you revoke it.
   - A migration that drops a table or a column waits for a person's approval. So does deleting a database, a bucket, a function or a site. (Rows, files and users are not on this list: an agent whose scopes allow it deletes those at once, so the page never says "destructive changes" or "drops data" in general.)
   - What it changes itself is in the audit log under its name. A change a person approves runs as that person and is logged under theirs.

   Then links: [other clients and tokens](/docs/start/mcp/), [`orvano mcp` on your own machine](/docs/start/local-mcp/), [approvals](/docs/start/approvals/), and `/llms.txt` for the docs as Markdown.
6. **Footer**: Docs, Security (`/docs/operate/security/`), GitHub, and the licences ("Server under Apache 2.0. CLI and SDKs under MIT.").

**Example session** (a real `<table>`, caption "Example: a coding agent adds a table, then asks to drop a column"): the tool names are the real MCP tools, the outcomes are the ones the docs describe (no row insert: a new table is closed to an agent without `admin`).

| Tool | What it did | Outcome |
|---|---|---|
| `describe_schema` | Read the tables and their rules | Done |
| `plan_migration` | Add table `ingredients` | Planned |
| `apply_migration` | Add table `ingredients` | Applied |
| `generate_types` | TypeScript types for the new table | Done |
| `plan_migration` | Drop column `recipes.legacy_slug` | Planned |
| `apply_migration` | Drop column `recipes.legacy_slug` | Waits for you |

Each outcome is a dot plus a word (`success`; `ink-muted` for Planned; `warning` for the last). Under the table: "Dropping a column loses data, so the change waits in the console until a person approves it." Below 560px each step becomes two lines (the tool and its outcome, then what it did), so nothing scrolls sideways.

**Docs snippets** (`docsFence(markdown, { page, heading, lang, startsWith })` returns the first fence of `lang` between `heading` and the next heading of any level; with `heading: null`, between the front matter and the first heading):

| Snippet | Page | Heading | Language | Must start with |
|---|---|---|---|---|
| install | `docs/start/install` | none (the intro) | `bash` | `curl -fsSL https://get.orvano.dev` |
| Claude Code | `docs/start/mcp-oauth` | `Claude Code` | `bash` | `claude mcp add` |
| Cursor | `docs/start/mcp-oauth` | `Cursor` | `json` | `{` |
| VS Code | `docs/start/mcp-oauth` | `VS Code` | `json` | `{` |

A heading line inside a fence (a `#` comment in bash) is not a heading. When feature 90 (or anyone) moves or renames one of these pages or headings, the build fails naming it, and the fix is one row in `snippets.ts`.

**Look**: page on `bg`, header, table and command blocks on `surface` or `surface-subtle` with `border` hairlines, no shadows, no gradients. Content is at most 1120px wide. Body text is 16px like the docs; section titles use `h1` (24/32). The hero title is the one step outside the scale: 32/40 (`display`) on a phone and 48/52 from 1024px (one step, weight 600), recorded in the design system README under *Typography*. The services are one hairline grid (two columns from 768px, one below), not cards. The page imports IBM Plex Sans 400, 500 and 600 and IBM Plex Mono 400 (latin) from Fontsource, as Starlight's `customCss` does not reach it, and preloads Sans 400 and 600. No motion but the 120 to 160ms hover colour change, off under `prefers-reduced-motion`.

**Scripts** (all `is:inline` plain JavaScript, since Astro may emit a processed script as a file): one in the head sets `data-theme` before the first paint with the rule of Starlight's `ThemeProvider` and marks `<html data-js>`; one at the end of the body runs the theme select (accessible name "Select theme", Auto, Dark, Light) and the copy buttons. A copy button says "Copy", then for 2 seconds "Copied", or "Selected" when the clipboard is refused and the text was selected instead; one polite status region says the same, and after "Selected" which keys copy it. CSS hides the select and the copy buttons unless `<html>` has `data-js`.

**Social preview**: `scripts/social-card.mjs` lays out the design system's cover (`docs/design/design-system/cover.html`: the mark's slabs and dot grid on the light `bg`) with "Orvano" and the tagline at 1200 by 630, and takes the picture with the Playwright Chromium already in the dev dependencies, using the site's own fonts and `tokens.css`.

**Metadata**:

| Tag | Value |
|---|---|
| `<title>`, `og:title` | `Orvano: the AI native backend you host yourself` |
| `description`, `og:description` | `Database, auth, storage, realtime, functions, sites, email and webhooks on one server you run, built for AI coding agents, with limits you set.` |
| canonical, `og:url` | `https://orvano.dev/` (Astro `site` plus `/`) |
| `og:type`, `og:site_name` | `website`, `Orvano` |
| `og:image` | `https://orvano.dev/social-card.png`, with `og:image:width` 1200, `og:image:height` 630 and `og:image:alt` "Orvano. The AI native backend you host yourself." |
| `twitter:card` | `summary_large_image` |
| `icon`, `sitemap` | `/favicon.svg`, `/sitemap-index.xml` |

**API surface**: `GET /` (static HTML) and `GET /social-card.png`. No Orvano endpoint changes.

**Value sourcing**:

| Action | Value displayed | Source |
|---|---|---|
| install, agent setups | the commands | the docs pages, through `docsFence` |
| copy button | the text copied | the text of the block beside it |
| server needs | "2 vCPUs, 4 GB of memory and 10 GB of free disk" | `content.ts`, checked against `start/install.mdx` by AC-7 |
| the "does not work yet" note | whether it shows | written on the page; AC-7 ties it to the install page's own "Until `get.orvano.dev` is live" sentence |
| theme | the chosen theme | `localStorage["starlight-theme"]` (`dark`, `light`, or empty for Auto), Starlight's own key, else `prefers-color-scheme` |
| every absolute address | the site origin | `Astro.site` (from `llms.config.mjs`) |
| social preview | words and colours | `content.ts` and `tokens.css`, through `scripts/social-card.mjs` |

**Key invariants**:

- No landing file holds the text of a command a reader copies.
- The landing page imports nothing from Starlight, and no docs page imports anything from `src/landing/`. `/docs/` belongs to feature 90, `/` to this one.
- The page claims only what is on `main`. When the beta ships, the install page and the landing page change together (AC-7 fails otherwise).

**Security model**: a public static page. No form, cookie, analytics or outside request. The two inline scripts read and write one `localStorage` key and the clipboard on a click. External links are plain links to GitHub.

**Critical test scenarios**:

- Happy path: open `/`, read the hero, copy the install command, and the clipboard holds the docs page's command; verifies **AC-1**, **AC-3**, **AC-6**.
- Drift: rename a heading in a fixture page and `docsFence` throws naming page and heading; change a command in the built page and the test fails; verifies **AC-6**, **AC-7**.
- Phone, dark, no JavaScript: at 320 and 375px nothing overflows, and with JavaScript off every command shows with no dead button; verifies **AC-10**, **AC-12**, **AC-13**.
- Theme round trip: choose Light on `/`, open `/docs/`, it is light, and the other way round; verifies **AC-10**.

## Build plan

Tracer bullet: first the whole pipe (page at `/`, one command read from the docs, its test), then thicken.

1. Remove the redirect; add `index.astro` with the head, the hero and the install section; `docsFence.ts`, `snippets.ts` with the install snippet, its unit tests; move the redirect test of `docs.spec.ts` out and add `landing.spec.ts` with the address and drift tests; satisfies **AC-1**, **AC-3**, **AC-6**, **AC-7**
2. The rest of the content: services, example session, agent section, footer, copy buttons, theme select, the full stylesheet; satisfies **AC-2**, **AC-4**, **AC-5**, **AC-9**, **AC-10**, **AC-13**
3. Metadata, the social preview script and PNG; satisfies **AC-14**
4. The rest of the tests (axe, phone widths, links, weight, themes, metadata) and what they find; the `llms` suite unchanged; satisfies **AC-8**, **AC-11**, **AC-12**, **AC-13**, **AC-15**

## Consequences

**Positive**:

- A visitor sees what Orvano is, and what is not ready, without opening the docs.
- A command changes in one place; the front page follows on the next build.

**Negative and tradeoffs**:

- The landing page has its own small header and theme script beside Starlight's, so a change to Starlight's storage key would split the two. AC-10's test catches it.
- Renaming a heading on two docs pages can now fail the build. The message says where to look.
- The social preview is a committed picture; a change to the tagline or tokens needs the script run again by hand.

## Follow-up

- **When a release carries `install.sh` and `get.orvano.dev` answers** (at the latest feature 100, whose scope row says so): change the status line, the note beside the command and the install page together.
- **Stale docs pages** (feature 90 owns them, told on 2026-12-22): `start/known-gaps` still lists storage, realtime, functions, sites and more as not built, `start/install` offers a release that has no `install.sh`, and `functions/runtimes-and-builds` says running a function comes later. The landing page therefore does not link to Known gaps yet; add it to the footer once that page is current.
- **Root `README.md`** still says there is no release and no security review; both lines need a look at the beta.
- **The deploy** (the user sets it up later): the live host today sends a content security policy with script hashes, so the page's inline scripts need theirs, or the policy needs building from `dist`.
- **Docs header**: the docs title still links to `/docs/`; whether it should lead to `/` is feature 90's call.
- **Full marketing site** stays deferred (scope, *Deferred*).
