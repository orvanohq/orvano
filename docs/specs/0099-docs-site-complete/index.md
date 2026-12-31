# 0099. Docs site complete: a regrouped sidebar, an API reference generated from the contract, tested search and links, and every v1 feature on a page that is true

**Date**: 2026-12-22
**Status**: Accepted

> Amended 2026-12-30 by [spec 0104](../0104-first-app-fixes/index.md): AC-18: the first app page has a type check step with its own `tsconfig.json`, names the `default` database, and says how a coding agent signs in and applies a migration. Node itself never checked the types, as the page once implied.

## Summary

Every feature shipped its own docs page as it was built, so the pages exist, but nobody had looked at them as one site. This feature does. It groups the sidebar by what a reader wants to do, adds an API reference that lists every operation of the HTTP API, proves that search finds the right page and that no link is broken, and corrects or fills in every page an inventory found wrong, thin or missing.

The reference is not written by hand. `Orvano.SdkGen` (the tool that already writes the SDKs and the CLI command list) writes it as Markdown pages from `contract/`, and CI fails when the pages and the contract disagree. No page changes its address. The one part of the feature left open is putting the site live at `orvano.dev/docs`: the deploy workflow needs a token only the maintainer can create, so it is its own later piece.

## Requirements

**User stories**:

- As a developer new to Orvano, I want to go from an installed server to a working app on one page, so that I know the parts before I read about each one.
- As a developer building an app, I want the sidebar to group pages by the thing I am working on, so that I find a page without knowing which release added it.
- As a developer or an agent calling the HTTP API, I want one reference that lists every operation, who may call it, what it takes, what it answers and which errors it can give, so that I never have to read the raw OpenAPI file.
- As someone who runs a server, I want every setting and every `orvano server` command on a page, so that I do not have to read the Compose file.
- As any reader, I want search to find the page I mean and every link to work, so that I can trust the site.

**Acceptance criteria**:

*Structure*

- **AC-1** (sidebar): `website/sidebar.mjs` holds the groups of *Sidebar*, in that order. Every page of the docs collection is in it exactly once. Every group label that exists today and still has pages keeps its name, so its `/_llms-txt/<set>.txt` address keeps answering.
- **AC-2** (addresses): no page that exists on `main` changes its address, so nothing needs a redirect. `Orvano`'s own code, the CLI, the console, `deploy/` and shipped servers link to these addresses.
- **AC-3** (long groups fold): the three reference groups are collapsed in the sidebar until the reader opens them or is on one of their pages. Every other group is open.
- **AC-4** (Markdown link): every docs page shows a "View as Markdown" link under its title, to the page's `.md` twin (spec 0085). It is a plain link that works without JavaScript, it is not part of the search index, and the 404 page has none.

*API reference*

- **AC-5** (generated): `Orvano.SdkGen` has a target `api-docs` that writes `website/src/content/docs/docs/api/reference/` from `contract/openapi.json`, `contract/errors.yaml`, `contract/events.yaml` and the hand written page map `website/api-reference.yaml`. The files are committed, carry the generated marker, are the same bytes on every machine, and are never edited by hand.
- **AC-6** (complete): every operation of the contract is on exactly one page, on all three surfaces (`client`, `server` and `management`), including those no SDK wraps: the realtime socket, the served file link and the tus uploads. A test counts them from the contract itself.
- **AC-7** (one home): a group of operations with no page, a map entry the contract does not have, a group on two pages, an unknown common error code, two headings with one anchor, or a type the pages cannot name stops the run with a pointer to the place, and writes nothing.
- **AC-8** (what an operation shows): its ID as the heading, its summary and description, method and path, who may call it (role, scope, guests, agents), whether it needs `Orvano-Project`, whether it takes `Idempotency-Key`, `Orvano-Dry-Run` or paging, its parameters, its body and its answers with the types they use, whether the answer holds a secret shown once, the MCP tool that runs it, and its error codes, each linked to the errors page. The codes almost every call can answer are listed once, on the reference's first page.
- **AC-9** (event list): the same target writes `docs/api/reference/events`, every event type of `contract/events.yaml` with its summary, its resource and its payload's fields, grouped by the part before the first dot.
- **AC-10** (no markup from the contract): text from the contract is escaped, so a summary cannot add HTML, a link or a table cell to a page.
- **AC-11** (drift): `generate --check` compares the pages with the contract in CI, where it already runs. A change to `website/api-reference.yaml` turns on the `dotnet` jobs in `ci-changes.sh`.
- **AC-12** (agents): the reference pages are in `llms.txt`, `llms-full.txt`, their own sets and their own `.md` files like every page. They are left out of `llms-small.txt`: `llms.config.mjs` builds the excluded ids from `website/api-reference.yaml` plus the reference's first page and the event list, in a list of their own (`referenceExclusions`), and the preamble's last sentence ends with `, the event list and the API reference (start at [Reading the reference](https://orvano.dev/docs/api/reference.md))` instead of naming each. They are also left out of the docs a server embeds for its MCP search (it embeds `.mdx` pages only), where the served contract and `explain_error` already answer the same.
- **AC-25** (embedded links): in the server's docs pack a link to a page it does not embed (a generated page: `docs/cli/commands`, everything under `docs/api/reference/`) becomes its public `https://orvano.dev` address, not an `orvano://` URI nothing answers, and an anchor holding a dot (an error code) is kept. A test fails when any `orvano://docs/` link in the pack names no page.

*Search and links*

- **AC-13** (search works): Starlight's own search (Pagefind: an index built with the site and read in the browser, with no outside service) finds the right page. A Playwright test opens the search box and types each query of *Golden queries*; the named page must be among the first five pages listed (a page's own sub results are not counted). Pages under `docs/api/reference/` weigh less in the index (Pagefind's `data-pagefind-weight`, set by a component override on their content), so guides come first for plain words while an operation ID (`row.create`) still finds its reference page.
- **AC-14** (links inside the docs): a Playwright test reads every built page and fails when an `href` or `src` that is relative, starts at `/` or is on `https://orvano.dev` names no built file, or when its anchor (percent decoded) is no `id` of the page it names. That covers the `.md` twins, the `llms*.txt` files and `/schema/orvano.json`.
- **AC-15** (links from outside the docs): a test fails when a `/docs/...` address in `contract/errors.yaml`, `console/src`, `server/src`, `cli/`, `deploy/`, `templates/`, `skills/`, `sdks/`, `runtimes/` or a root Markdown file names a page or anchor that does not exist. An address counts when `/docs/` starts a quoted string or a link target, or follows `orvano.dev`; `/v1/docs/`, relative paths into the repository's own `docs/`, `AGENTS.md` files and build folders do not. An address built in code (`/docs/${…}`, or an error code appended to `/docs/api/errors/#`) is checked up to its first built part. Those paths turn on the `docs_e2e` job in `ci-changes.sh`, also for the Markdown and `skills/` paths whose blocks end early there.

*Content*

- **AC-16** (every feature has a page; checked row by row against the inventory by `/check verify`, like AC-17 and AC-22): each v1 feature in the *Inventory* of [rationale.md](rationale.md) has a page that says what it does, how to use it from where it is used (console, CLI, SDK, API or MCP) and its limits. Nothing on a page says a shipped feature is still to come.
- **AC-17** (stale claims fixed): every row of the inventory's *Wrong or stale* table is corrected against the code, and every row of *Thin* is filled in.
- **AC-18** (first app): the new page `docs/start/first-app` goes from a running server to a signed in user writing a row that only they can read, with the CLI and the TypeScript SDK. It follows *First app*, and `/check verify` runs it against a real server.
- **AC-19** (settings): the new page `docs/operate/settings` lists every variable `deploy/.env.example` or `deploy/compose.yaml` reads, with its default and what it does, and says how to change one on a server set up with `orvano server init`, with Compose by hand and on Coolify. A CLI unit test (beside `DocsCommandLineTests`, in the `dotnet` jobs that `deploy/` and docs pages already turn on) fails when the page and those files disagree, by the rule in *Settings*.
- **AC-20** (MCP tools stay true): a server unit test fails when the tool tables of `docs/start/mcp` and the `x-mcp` marks of the contract differ in a tool, its scope or its destructive mark. The scope is `x-orvano-agent-scope`, else `x-orvano-scope`; `none` is written `any`. A destructive tool has the word `(destructive)` after its name.
- **AC-21** (deliverable events): the section "Event types" of the webhooks page is a table whose first column is the type in backticks, one row per type a webhook or an event trigger can receive, and a server unit test compares it with `DeliverableEvents` both ways.
- **AC-22** (known gaps): `docs/start/known-gaps` lists only gaps that are real in this version (*Known gaps*).
- **AC-23** (accessible): the new pages, one reference page of each surface and the open search box pass axe in light and dark.

*Left open*

- **AC-24** (ready for `/docs`): the build is static, every file it writes is under `/docs/`, `/_astro/`, `/pagefind/`, `/_llms-txt/` or `/schema/`, or is a file at the root, which the link test of AC-14 checks, and no workflow deploys it. How the landing page (feature 92) and the docs share the domain is the deploy's to settle: both are one static site. "Live at `orvano.dev/docs`" stays open in the scope, with the reason.

## Decision

**Chosen option**: keep Starlight and every page address, regroup the sidebar, and generate the API reference as committed Markdown with `Orvano.SdkGen`.

The reference is ordinary pages, so the sidebar, search, `llms.txt`, the `.md` twins, the link test and axe all cover it with no special case.

**Implementation skills**: `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`) for the search and link tests.

## Rationale

The inventory, the options and the reasoning: see [rationale.md](rationale.md).

## Feature design

**Sidebar** (groups in order; new groups and pages are marked):

| Group | Pages |
|---|---|
| Start here | overview, **first app (new)**, install, install a release, Coolify and Dokploy, first run, setup check, known gaps |
| Projects (new group) | projects and platforms, project overview, command palette, members and roles, API keys, audit log, logs |
| Auth (new group) | password, passwordless, Google and Apple, sessions, users and labels, abuse protection |
| Database | databases, tables and migrations, permissions, rows, typed queries, transactions, SQL console |
| Storage | unchanged |
| Realtime | unchanged |
| Functions | unchanged |
| Sites | unchanged |
| Email (new group) | setting up email, account emails, sending, topics, templates, scheduling |
| Webhooks | unchanged |
| AI agents (new group) | MCP server, local MCP, MCP sign in, MCP resources and prompts, agent tokens, approvals, skills, docs for agents, the AI area |
| CLI | unchanged |
| SDKs | unchanged |
| Operate | check your server, monitoring, **settings (new)**, backups, upgrades, function sandbox, verify a release, security |
| Concepts | unchanged |
| API | overview, errors, pagination, safe retries, dry runs, rate limits, the contract, **event list (new, generated)**, **reading the reference (new, generated)** |
| Client API, Server API, Management API (new, generated, collapsed) | one page per entry of `website/api-reference.yaml` |

A page keeps the address its first group gave it (`docs/start/mcp` stays under AI agents). `sidebar.mjs` reads `website/api-reference.yaml` for the three reference groups, so a page added to the map is in the sidebar at once.

**The page map** (`website/api-reference.yaml`, read strictly: an unknown key stops the run):

| Key | What |
|---|---|
| `version` | `1` |
| `common_errors` | the codes listed once on the first page and left out of each operation. Each must exist and be declared by an operation |
| `callers` | the one kind of caller (`user`, `api_key` or `agent`) of an operation whose contract cannot say it: every client or server operation that needs a credential and no scope must be here, and one that refuses agents may be. An entry the contract does not have stops the run |
| `pages[].path` | `<surface>/<name>`, the page's address under `docs/api/reference/` and the surface it shows |
| `pages[].title`, `label`, `description` | the page's front matter; titles are unique across the map |
| `pages[].intro` | Markdown at the top, linking to the guides |
| `pages[].groups` | the operation groups on the page, in order; within a group, contract order |

**Inputs and outputs**:

| Value shown | Source |
|---|---|
| Operation ID, summary, description, method, path | `openapi.json` `paths` |
| Surface and group | `x-orvano-sdk` |
| Who may call it | `security`, `x-orvano-role`, `x-orvano-scope`, `x-orvano-agent-scope`, and `callers` of the page map |
| Idempotency, dry run, paging, a secret shown once | `x-orvano-sdk` flags |
| MCP tool | `x-mcp` |
| Parameters, body, answers, types | `parameters`, `requestBody`, `responses`, `components.schemas` |
| Error codes | `x-orvano-errors`; the title and status of the common ones from `errors.yaml` |
| Event types, resources and payload fields | `events.yaml` |
| Page grouping, titles and intros | `website/api-reference.yaml` |
| Setting names and defaults | `deploy/.env.example` and `deploy/compose.yaml`, compared by a test; the words are written by hand from the options classes |

Fields have no description today, because the contract carries none (its types' XML docs are not exported). The pages show a field's description as soon as the contract has one. See *Follow-up*.

**Golden queries** (query, page expected in the first five results):

| Query | Page |
|---|---|
| `install` | `docs/start/install` |
| `api key` | `docs/start/api-keys` |
| `magic link` | `docs/start/passwordless-sign-in` |
| `row rules` | `docs/database/permissions` |
| `upload a file` | `docs/storage/buckets-files` |
| `presence` | `docs/realtime/presence-broadcast` |
| `cron` | `docs/functions/triggers` |
| `custom domain` | `docs/sites/custom-domains` |
| `webhook signature` | `docs/webhooks` |
| `claude code` | `docs/start/mcp` or `docs/start/local-mcp` |
| `backup` | `docs/operate/backups` |
| `smtp` | `docs/start/email` |
| `row.create` | `docs/api/reference/client/rows` |
| `idempotency` | `docs/api/idempotency` |

**First app** (`docs/start/first-app.mdx`): a Node script, so there is no browser, platform or framework to set up first.

| Part | Choice |
|---|---|
| Before | a running server (the install page), Node 26, the CLI signed in and linked to a project (`orvano login`, `orvano link`) |
| Table | `notes` (`title` text, `done` boolean) with rules that let a signed in user create rows and only the owner read, change and delete them, from the migration file `samples/cli/first-app/`, applied with `orvano db migrate up` |
| Types | `orvano types` |
| Code | `samples/typescript/first-app/first-app.ts`, on the `orvano` package with the generated `orvano-types.ts` beside it: signs up a user with email and password, creates a note, lists that user's notes, then signs up a second user who sees none. (A guest gets `404` `db.table_not_found`, since no rule names guests; the page says so) |
| Settings the script reads | `ORVANO_URL` and `ORVANO_PROJECT` from the environment; `orvano whoami` shows both |
| Email verification | the page says how the project's verification setting changes the first step |
| Next | links to the Next.js, Flutter and agent guides |

**Settings** (`docs/operate/settings.mdx`): one table per area with the columns Variable, Default and What it does. The set is every `${NAME…}` in `deploy/compose.yaml` plus every `NAME=` line (commented or not) in `deploy/.env.example`. The default is the one after `:-` in the Compose file; a `:?` variable is written "required", one with neither "empty". `ORVANO_VERSION` is written "your release", since the repository's own value is a development version. The test compares the names both ways and the defaults of those with a `:-`. Every other setting of the server (the `Area__Setting` form) is explained once, with how to add one, and named on the page of its feature.

**Known gaps** (what stays, each checked against the code): the command line tool is not code signed; no `date` column type; one server only; no promise that the API stays the same before v1.0; and the parts put off past v1 that people look for (more OAuth providers, two factor sign in, teams, SMS and push, more runtimes than Node.js, Dart and .NET, full text and vector search, a CDN), with a link to the scope. The page's title changes to "Known gaps"; its address stays.

**New pages** are `.mdx` with no component but `<Sample>`, so the server embeds them. The generated ones are `.md`.

**Key invariants**:

- One source per fact: a list that code owns (operations, events, errors, commands, MCP tools, settings, deliverable events) is generated from it or compared with it by a test.
- The generator never guesses: what it cannot place or name stops the run.
- A page's address is forever. A later move needs a redirect and a change to every link the test of AC-15 finds.

**Security model**: public static pages built from public files. The management reference describes operations whose contract is already public in the repository and served by every instance; it says which role each needs and adds no access. An example never holds a real key. The pages describe no unfixed finding (`SECURITY.md`).

**Critical test scenarios**:

- Every operation of the contract appears once, counted from the document: **AC-6**.
- A new group with no page, and each malformed map, stops the run: **AC-7**.
- A summary with HTML, a link and a pipe comes out as plain text: **AC-10**.
- Each golden query finds its page through the real search box: **AC-13**.
- A link to a missing anchor fails, inside the docs and from the console: **AC-14**, **AC-15**.
- A variable added to `.env.example` and not to the page fails: **AC-19**.

## Migration plan

No data and no address moves. The PR reorders `sidebar.mjs`; a branch that adds a page to an old group rebases by placing it in the new one.

## Build plan

Tracer Bullet: one generated page through every layer first, then the rest.

1. The generator target, the page map, its tests and the fixture, with the CI path, Prettier and line ending entries; satisfies **AC-5**, **AC-6**, **AC-7**, **AC-8**, **AC-10**, **AC-11**.
2. The event list from `events.yaml`; satisfies **AC-9**.
3. The sidebar (each new page enters it in the step that writes it), the collapsed groups, the `llms-small.txt` exclusions and preamble, the "View as Markdown" link; satisfies **AC-1**, **AC-2**, **AC-3**, **AC-4**, **AC-12**.
4. The link tests, the search test with the reference's lower weight, and the docs pack's links to pages it does not embed; satisfies **AC-25**, **AC-13**, **AC-14**, **AC-15**, **AC-24**.
5. The wrong and stale claims, the thin pages and the known gaps, area by area; satisfies **AC-16**, **AC-17**, **AC-22**.
6. The new pages (first app, settings) and the lists compared with code (MCP tools, deliverable events, settings); satisfies **AC-18**, **AC-19**, **AC-20**, **AC-21**. Then run the server's own docs search test (`DocsPackTests`), since new pages compete in it.
7. axe on the new pages and the search box; satisfies **AC-23**.

## Consequences

**Positive**:

- A change to the API shows up in the reference in the same pull request, or CI fails.
- Broken links and lists that drift from the code fail CI instead of waiting for a reader.
- The sidebar has room for the next feature: a page goes into the group a reader would look in.

**Negative / tradeoffs**:

- An API change writes one more set of generated files, so its diff is longer.
- `llms-full.txt` grows by about a third. Agents with a small window have `llms-small.txt`, the sets and the single pages.
- The reference has field names and types but few field descriptions, until the contract carries them.
- Addresses and groups no longer match for some pages (`/docs/start/mcp/` is under AI agents). Moving them would break links in servers already installed.

**Neutral**:

- `sidebar.mjs` items stay flat slugs, as spec 0085 needs.
- Amends spec 0085: AC-4's list of sets, AC-5's exclusions and the *Index preamble*.

## Follow-up

- [x] Put the site live at `orvano.dev/docs`: published by hand on 2026-12-28 and again on 2026-12-30, and by a workflow from spec [0103](../0103-cloudflare-deploys/index.md) on, first on 2026-12-31.
- [ ] Serve `.md` as `text/markdown; charset=utf-8` and `.txt` as `text/plain; charset=utf-8` on the live site (spec 0085). Built by spec 0103; the first deploy still answered with no charset, and this closes when the live site shows it.
- [ ] Export field descriptions into the contract from the XML docs of `Orvano.Wire`, so the reference, the SDKs and MCP input schemas carry them. It changes every generated file, so it is its own change.
- [ ] `orvano server` runs Compose with its own files only, so a `compose.override.yaml` is ignored. Decide whether to support one. The docs say what works today.
