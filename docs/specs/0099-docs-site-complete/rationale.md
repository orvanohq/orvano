# 0099. Docs site complete: rationale

## Context

Since spec 0004 every feature has added its own docs page as it shipped. That gave the site 96 pages, but each was written by the session that built the feature, at the time it was built. Three problems follow. The sidebar put most pages under "Start here" (38 of them), because that was the only general group. Pages written early still say that things which have since shipped will come later. And the HTTP API, 342 operations, has no reference at all: a reader gets the raw OpenAPI file or the SDK.

The public beta (feature 100) sends strangers to this site. Orvano's users are developers and their coding agents, and an agent believes what a page says. A page that says "not yet" about a shipped feature, or an install page that leaves out a required setting, costs a user the feature or the install.

Some things limit the design. Installed servers answer errors with a `docs_url` into this site, and the CLI, the console and the deploy files link to it, so an address that changes breaks in software already in use. Spec 0085 made one flat sidebar list feed the navigation, `llms.txt` and the sets. CI already regenerates and compares generated files. And features 89 (console) and 92 (landing page) change the same folder at the same time.

## Options considered

### Option 1: Markdown reference pages written by `Orvano.SdkGen` (chosen)

A new target of the tool that writes the SDKs renders the contract as ordinary Markdown pages, committed and compared in CI.

**Pros**:
- Ordinary pages: the sidebar, search, `llms.txt`, the `.md` twins, the link test and axe cover them with no extra code.
- The strict reader, the escaping, the drift check and a precedent (the CLI command list, spec 0070) exist.
- It knows Orvano's own marks (roles, scopes, MCP tools, dry runs, secrets shown once), which is what a caller needs and what a general tool drops.

**Cons**:
- About 430 KB of generated files in the repository, and a longer diff for each API change.
- We own the page layout.

### Option 2: a Starlight OpenAPI plugin (`starlight-openapi`)

**Pros**:
- Little code of ours; pages come from the OpenAPI file at build time.

**Cons**:
- Its pages are routes, not entries of the docs collection, so `llms.txt`, the `.md` twins and `sidebar.mjs` would not see them, against spec 0085.
- It does not know the `x-orvano-*` marks, so roles, scopes and MCP tools would be missing.
- One page per operation gives 342 sidebar entries.
- One more dependency tied to Starlight's version.

### Option 3: an interactive reference (Scalar, Redoc, Stoplight Elements)

**Pros**:
- Polished, with a "try it" console.

**Cons**:
- A large script that renders in the browser: nothing for agents, for search or without JavaScript, and its own look and accessibility.
- "Try it" has no server to call: each reader hosts their own, and pasting a server's key into a public site is a habit we should not teach.

### Option 4: MDX pages with a component that reads the contract at build time

**Pros**:
- No committed output.

**Cons**:
- A second reader of the contract, in JavaScript, beside the strict C# one.
- The server embeds `.mdx` pages for its MCP search and may meet only three components, so it would need a C# twin.

## Rationale

The reference has to serve a person in a browser and an agent reading Markdown, and be true. Option 1 gets all three from parts that exist: the site treats the pages as its own, and `generate --check` already guards every other generated file. The layout code we take on is small, and it is what lets a page say "a console or CLI sign in with the role `developer` or higher" where a general tool would say "bearer".

We show the management surface, not only `client` and `server`. No SDK wraps it, so people who automate a server (or whose agents do) have nothing else to read; its contract is public in the repository and served by every instance. Each page says that it changes with the console and the CLI.

Regrouping without moving pages is the cheap half of a clear structure: readers see groups, not addresses. Redirects were the alternative, but a static host's redirect does not carry the anchor of an error code, and every installed server holds the old address.

Search stays with Pagefind. A hosted search would send what readers type to another company, need an account, and index the site only once it is live. What was missing is proof that it finds things, so it gets a test with real queries.

The lists that went stale were the ones nobody compares with anything: the MCP tools, the settings, the event types. Rewriting them by hand would fix this release only, so each gets generated or gets a test.

## Inventory

Every v1 feature against its page, as found on 2026-12-22. Features with no reader facing part (1 to 3, 17, 40, 41, 72, 80, 99 and the gates) have no page of their own; what a reader needs from them is on the pages named. Paths are under `docs/`.

| Feature | Page | Found |
|---|---|---|
| 4 Compose stack, 93 Install script | `start/install`, `start/install-a-release`, `start/coolify-and-dokploy` | wrong in places |
| 5 Console shell, 103 Console on Vite | no page of its own; each area's page has its console part | good |
| 6 Docs site, 91 Machine readable docs | `start/docs-for-agents` | good |
| 7 Tenancy | `concepts/project-isolation`, `concepts/ids` | stale |
| 8 API conventions | `api/overview`, `errors`, `pagination`, `idempotency`, `dry-runs`, `rate-limits` | good |
| 9 Contract | `api/contract` | **no reference** |
| 10 Events | `concepts/events` | stale, **no list** |
| 11 Secrets encryption | `concepts/secrets-encryption` | stale line |
| 12 Admin and sign in | `start/first-run` | thin |
| 13 Members | `start/members-and-roles` | good |
| 14 Projects | `start/projects-and-platforms` | stale |
| 15 API keys | `start/api-keys` | thin |
| 16 Audit log | `start/audit-log` | stale line |
| 18 Sessions | `start/sessions` | stale line |
| 19 Auth emails, 102 Account emails | `start/email`, `start/account-emails` | thin |
| 20, 23, 24 Sign in methods | `start/password-sign-in`, `passwordless-sign-in`, `google-and-apple-sign-in` | thin |
| 21, 25 TypeScript, Next.js | `sdks/typescript`, `sdks/nextjs` | thin |
| 22, 26 Dart, Flutter | `sdks/dart`, `sdks/flutter` | thin |
| 27 Abuse protection | `start/abuse-protection` | thin |
| 28 Users | `start/users-and-labels` | good |
| 29 Permissions | `database/permissions` | good |
| 30, 33, 34 Tables, table editor, schema pages | `database/tables-and-migrations`, `database/rows` | stale line |
| 31, 32 Rows, transactions | `database/rows`, `database/transactions` | good |
| 35 SQL console | `database/sql-console` | stale |
| 36, 67, 73 CLI | `cli/quickstart`, `cli/reference`, `cli/commands` and the CLI pages | thin |
| 37 Typed models | `database/typed-queries` | thin |
| 38 Agent tokens | `start/agent-tokens` | stale |
| 39, 76 MCP | `start/mcp` | stale list |
| 42 to 48 Storage | the Storage group | one broken link |
| 49 to 53 Realtime | the Realtime group | stale envelope |
| 54 Sandbox | `start/function-sandbox` | thin |
| 55 to 58, 60, 61 Functions | the Functions group | stale lines |
| 59, 87 Logs | `start/logs` | good |
| 62, 63 Webhooks | `webhooks` | thin |
| 64, 65 Email | `email/*` | good |
| 66 Config as code | `cli/config-as-code` | good |
| 68 Local dev | `cli/local-dev` | good |
| 69 C# SDK | `sdks/csharp` | good |
| 70, 71 Skills, init | `start/skills`, `cli/init` | good |
| 74, 77, 78, 79 Agents | `start/mcp-oauth`, `mcp-resources-prompts`, `local-mcp`, `ai-console` | good |
| 75 Approvals | `start/approvals` | stale |
| 81 to 85 Sites | the Sites group | one stale line |
| 86, 88 Overview, palette | `start/project-overview`, `start/command-palette` | thin |
| 94 Setup check | `start/setup-check` | good |
| 95 Upgrades | `operate/upgrades` | one wrong claim |
| 96 Backups | `operate/backups` | good |
| 97 Metrics | `start/monitoring` | one wrong claim |
| 98 Supply chain | `operate/verify-a-release` | good |
| 99 Security | `operate/security` | one wrong line |
| 104 Databases | `database/databases` | wrong and thin |
| All server settings | spread over the pages | **no page** |
| First steps in one place | none | **no page** |

### Wrong or stale

| Page | What it says | What is true |
|---|---|---|
| `start/known-gaps` | storage, realtime, functions, webhooks, email, sites, agents and more do not exist | all shipped |
| `docs` (overview) | pre alpha, and links to almost nothing | name each service and where to start |
| `start/install-a-release` | the `.env` steps leave out `ORVANO_EXECUTOR_TOKEN`; four services; backup and upgrade by hand | the token is required; five services; `orvano server backup` and `upgrade` |
| `start/install` | points at volume backups | `orvano server backup`; the folder table lacks `backups/` |
| `start/coolify-and-dokploy` | only a hand made backup | the built in backups work there too |
| `operate/upgrades`, `start/monitoring` | move changes to `compose.override.yaml` | `orvano server` runs Compose with its own files only |
| `operate/security` | "the backup key" | backups are sealed with the master key |
| `start/sessions` | Google and Apple come later; fixed lifetimes | shipped; lifetimes are settings |
| `start/projects-and-platforms`, `concepts/project-isolation` | one schema and two roles per project; iOS and Android callbacks come later | a schema and a SQL login per database; shipped |
| `start/audit-log` | agents will read it later | an agent reads its own changes today |
| `concepts/secrets-encryption` | function secrets come later | shipped |
| `concepts/ids` | 13 prefixes | about 40 |
| `concepts/events`, `realtime` pages | the old row event shape | the resource names the database; the data carries `database` and `database_id` |
| `start/email` | a tab "Email templates"; no project SMTP | the tab is "Emails"; a project can have its own server |
| `database/databases` | `default` is outside the limit | it counts |
| `samples/typescript/databases.ts` | adds a column to a table that does not exist | creates the table first |
| `database/sql-console` | one login per project | one per database |
| `database/tables-and-migrations` | the `file` type comes later | shipped, with `bucket` and `on_row_delete` |
| `storage/buckets-files` | links to `/docs/api/safe-retries/` | `/docs/api/idempotency/` |
| `functions/runtimes-and-builds` | calling a function comes later | shipped |
| `functions/deployments-and-secrets` | an agent deploys with `functions.write` | it needs `admin` too |
| `sites/static-sites` | pruning previews comes later | previews are pruned daily |
| `start/approvals` | three delete kinds | four, with `database_delete` |
| `start/mcp` | 67 tools, no destructive marks | 72 tools, 11 marked destructive |
| `start/agent-tokens` | an old scope list | sites, realtime, databases, backups and usage too |
| `deploy/README.md`, a comment in `deploy/compose.yaml` | old settings table, network and volume counts, a link to a page that does not exist | as the Compose file says |

### Thin

| Page | Missing |
|---|---|
| `database/databases` | the limit setting, reserved names, the error codes, deleting as an agent, the MCP argument, `orvano.json` |
| `start/api-keys` | the scope `auth.forward_client_ip` |
| `start/first-run` | the setup check that opens after the claim; the claim made by `orvano server init` |
| Sign in pages | codes `auth.method_disabled`, `auth.sign_up_disabled`, `auth.user_blocked`; where the console switches a method on; the breached password setting |
| `sdks/typescript`, `sdks/dart` | links to rows, files, realtime and topics |
| `database/typed-queries` | types for a database other than `default` |
| `cli/reference` | `server upgrade`, `rollback` and `status`, `skills`, and their flags |
| `start/function-sandbox` | sites share the executor; warm containers |
| `start/command-palette` | the databases page |
| `webhooks` | the event types, as a list |
| Pages naming `deploy/.env` | `/opt/orvano/.env` on a server from the install script |

Correct as they are, checked claim by claim: the pages marked good.

## Cross check

Read on 2026-12-22 by a different model from the one that wrote the spec. It found twelve gaps, all resolved in the spec: links from the server's embedded docs to generated pages (now AC-25), the rule for which outside addresses count (AC-15), the named way to rank the reference lower (AC-13), how the `llms-small.txt` exclusions are built (AC-12), the exact set and defaults of the settings page (AC-19), the files a build may write (AC-24), how the MCP tables are compared (AC-20), the order of the sidebar and the new pages (*Build plan*), the content of the first app (*First app*), the event table's format (AC-21), what counts as a link (AC-14), and which gaps stay (*Known gaps*).

## Review

A fresh model reviewed the built change on 2026-12-22 against the code. It found seven things, all fixed: the reference said too broadly who may call an operation that needs no scope (now `callers` in the page map, which the generator demands), the settings page left out Coolify, the backup folder's owner on Coolify, `compose.yaml` and `Caddyfile` replaced by an upgrade of a hand made install, email an agent never sends, the mode of a hand made `.env`, and an MCP claim that was too wide.

## References

- [0085 Machine readable docs](../0085-machine-readable-docs/index.md), [0070 Full CLI command set](../0070-full-cli-command-set/index.md) (the `cli-docs` target), [0015 SDK generator](../0015-sdk-generator/index.md), [0069 MCP resources and prompts](../0069-mcp-resources-prompts/index.md) (the server's docs pack), [0004 Docs site skeleton](../0004-docs-site-skeleton/index.md)
