# Docs site

## Overview

The Orvano documentation, npm package `@orvano/website` (private), built with Astro 7 and Starlight. Static output with machine readable `llms.txt`, `llms-full.txt`, `llms-small.txt`, one file per sidebar group and every page also served as Markdown at `/<page id>.md` (spec 0085). Every docs page lives under `/docs/`; `/` is the landing page, a plain Astro page outside Starlight's shell (spec 0100). All of it is themed from the design tokens, with code samples compiled in CI (feature 6, spec 0004). IBM Plex Sans and Mono come from Fontsource; Playwright and axe test the built site.

## Key files

| File | Owns |
|---|---|
| `astro.config.mjs` | Starlight setup: `site`, title, social links, site title component, fonts and CSS, the llms plugin and route middleware |
| `sidebar.mjs` | The sidebar, the one list of groups and pages, grouped by what a reader wants to do and not by address (spec 0099; an address never changes): Starlight, the llms sets and the `llms.txt` index all read it (spec 0085) |
| `llms.config.mjs` | The `starlight-llms-txt` options: the `llms.txt` preamble and index from the sidebar and each page's front matter, one set per group, the pages `llms-small.txt` leaves out; a sidebar slug with no page or a page with no title fails the build |
| `api-reference.yaml` | The page map of the API reference (spec 0099): which page shows each operation group, the common error codes and who may call an operation the contract cannot say. Read by `Orvano.SdkGen` and `sidebar.mjs` |
| `src/content/docs/docs/api/reference/` | The API reference and the event list, written by `Orvano.SdkGen` (target `api-docs`) from `contract/`; never edit, excluded from Prettier |
| `src/components/PageTitle.astro`, `MarkdownContent.astro` | Starlight overrides (spec 0099): the "View as Markdown" link under each title, and the lower search weight of the reference pages |
| `src/pages/[...slug].md.ts` | Serves every page at `/<id>.md` through the plugin's own `entryToSimpleMarkdown`, so each page is a verbatim slice of `llms-full.txt` |
| `src/pages/index.astro` | The landing page at `/`: its head, sections and the two small inline scripts (theme, copy) (spec 0100) |
| `src/landing/` | What the landing page is made of: `content.ts` (its words), `snippets.ts` and `docsFence.ts` (its commands, read from the docs pages at build time), `Command.astro`, `icons.ts`, `landing.css` |
| `scripts/social-card.mjs` | Draws `public/social-card.png`, the landing page's link preview; run `social-card` after its title or colours change and commit the PNG |
| `src/routeData.ts` | Route middleware that adds each docs page's `<link rel="alternate" type="text/markdown">` |
| `ec.config.mjs` | Expressive Code options: code block themes, borders and backgrounds from the tokens |
| `src/content/docs/docs/` | The pages, in Markdown or MDX, served under `/docs/` |
| `src/content.config.ts` | The docs content collection, and the `errors` collection read from `../contract/errors.yaml` |
| `src/styles/tokens.css` | Generated from `docs/design/design-system/tokens.json` by `scripts/tokens.mjs`; never edit by hand |
| `src/styles/theme.css` | Maps Starlight's variables onto the tokens; focus rings, current sidebar item |
| `src/components/Sample.astro` | `<Sample file="...">`: shows a file from `samples/` as a code block |
| `src/components/Starter.astro` | `<Starter runtime="node22" file="index.js">`: shows a file of a runtime's starter from `../runtimes/<id>/template/`, the same files the CLI writes and the executor tests build (spec 0055) |
| `src/components/SiteTitle.astro` | The header mark and "Orvano" title |
| `src/components/ErrorCode.astro` | One error code on `docs/api/errors.mdx`, a heading whose `id` is the code, so every problem's `docs_url` lands on it |
| `src/components/ErrorList.astro` | The whole code list on `docs/api/errors.mdx`, grouped by area and rendered from the `errors` collection |
| `samples/` | Code samples pages show; `samples/typescript/` compiles under its own strict `tsconfig.json` against the workspace `orvano` package (TypeScript samples call Orvano through the SDK, not a bare `fetch`); `samples/next/` compiles the same way with React JSX and the `next` types (`samples:check` runs both); `samples/dart/` is a Dart package with a path dependency on `sdks/dart/orvano`, analyzed by the Dart CI job; `samples/flutter/` is a Flutter package on `sdks/dart/orvano_flutter`, analyzed by the `flutter` CI job (spec 0025); `samples/csharp/` is `Orvano.Sdk.Samples.csproj` (in `Orvano.slnx`, Native AOT), whose `Program.cs` runs one sample by name and which the `csharp-sdk` CI job publishes (spec 0073); `samples/cli/` holds CLI migration files, which the CLI's own tests parse (spec 0031), and `samples/cli/bodies/` request bodies a CLI test sends as they are (spec 0070), and `samples/cli/config/orvano.json` the config sample the CLI tests read (spec 0075), both kept out of the migration folder |
| `src/content/docs/docs/cli/commands/index.md` | The CLI command list, written by `Orvano.SdkGen` (target `cli-docs`, spec 0070) from the contract and `cli/commands.yaml`; never edit, excluded from Prettier, refreshed by `generate` |
| `src/pages/schema/orvano.json.ts` | Serves `../contract/orvano.schema.json` at `/schema/orvano.json`, the `$schema` every `orvano.json` names (spec 0075); run the contract export first |
| `scripts/check-colours.mjs` | Fails `lint` on any raw colour in `src/` outside `tokens.css` |
| `scripts/check-samples.mjs` | Fails `lint` on code fences outside the inline allow list, direct `<Code>`, samples no page shows, `json` or `yaml` blocks that do not parse, and `http` request lines to `/v1/` that match no operation in `../contract/openapi.json` (spec 0085) |
| `tests/` | Playwright and axe tests against the built site |

## Commands

```bash
pnpm --filter @orvano/website dev
pnpm --filter @orvano/website build   # writes the static site to website/dist
pnpm --filter @orvano/website tokens  # regenerate src/styles/tokens.css after tokens.json changes
pnpm --filter @orvano/website social-card  # redraw public/social-card.png
pnpm --filter @orvano/website lint    # token check, colour check, sample rules, then ESLint
pnpm --filter @orvano/website typecheck  # astro check, then compiles every sample
pnpm --filter @orvano/website test    # node:test suites for the check scripts
pnpm --filter @orvano/website test:e2e  # Playwright and axe against website/dist on port 3200 (build first)
```

## Conventions

- Every service feature ships a docs page with a code sample that CI compiles.
- Voice follows the design system: plain, second person, sentence case, no exclamation marks.
- Code a reader might copy goes in a file under `samples/` and onto the page with `<Sample file="typescript/name.ts">`, never a `ts` fence or a direct `<Code>`. Only bash, sh, json, jsonc, yaml, toml, dotenv, http, text, diff and xml (the iOS and Android setup snippets, spec 0025) may be written inline; a new language goes into `check-samples.mjs` on purpose.
- `Sample.astro` picks a sample's language by its file ending (`.ts`, `.tsx`, `.dart`, `.cs`, `.csproj`, `.json`); a new sample language adds its ending there. `check-samples.mjs` treats the setup files (`tsconfig.json`, `pubspec.yaml`, `pubspec.lock`, `analysis_options.yaml`, `.gitignore`) and dot folders (`.dart_tool/`) as no samples, skips `.csproj` files, `csharp/Program.cs` and the `bin/` and `obj/` folders, and lets the generated types files `typescript/orvano-types.ts`, `typescript/first-app/orvano-types.ts`, `dart/orvano_types.dart` and `csharp/OrvanoTypes.cs` (written by `orvano types`, imported by samples, excluded from Prettier, ESLint and `dart format`) go unshown (spec 0036).
- The error code list on `docs/api/errors.mdx` is generated from `contract/errors.yaml` by `<ErrorList />`; never add a code by hand. A Playwright test fails when a code in the file has no anchor on the page (spec 0007).
- Every page sits under `src/content/docs/docs/` and gets a sidebar entry in `sidebar.mjs`, which also places it in `llms.txt` and its group's set. Example addresses use `https://orvano.example.com`.
- The landing page holds no command text: each one is a `docsFence` read of a docs page (`src/landing/snippets.ts`), so renaming a heading it reads in `start/install.mdx` or `start/mcp-oauth.mdx` fails the build until the snippet follows. Spec 0100 names the docs pages that back each sentence about a service in `content.ts`, and `tests/landing.spec.ts` finds the words there. When `get.orvano.dev` goes live, the note on the install page and the one marked `data-not-live` on `/` leave together (spec 0100, AC-5 to AC-7).
- A list the docs repeat from code is compared with it by a test (spec 0099): the MCP tools and the webhook event types (`DocsTablesTests`), `docs/operate/settings` with `deploy/compose.yaml` and `.env.example` (`DocsSettingsTests`), the sidebar (`tests/docs.spec.ts`). A new tool, deliverable event or Compose variable updates its page in the same change.
- `public/_headers` holds the live site's headers. Cloudflare drops a type's charset, so `/*.md` and `/*.txt` set it there; a new kind of text file needs its own rule, and no two rules may set the type of one address (spec 0103).
- A merge to `main` publishes this site at once, while a CLI or server change waits for the next release (spec 0104). So a page says only what is true on the released version and the next one, uses a command form both take, and says a difference in words ("the first beta ...") with a link to *Breaking changes*, the one section that names other versions.
- `tests/links.spec.ts` fails on a broken link or anchor inside the build and on a docs address elsewhere in the repo (contract, console, server, CLI, `deploy/`, skills, SDKs) that names no page; `tests/search.spec.ts` holds the golden queries.
- Colours only through the token names (`var(--brand)`, `var(--surface-subtle)`); `lint` rejects hex values and colour functions with literals.

## Gotchas

- Run Prettier from the repo root (`pnpm exec prettier --write website`): run inside `website/` it does not read the root `.prettierignore` and rewrites the generated reference pages, which `generate --check` then refuses.
- A table that scrolls sideways needs something focusable in it (a link), or axe reports `scrollable-region-focusable`.
- Expressive Code options go in `ec.config.mjs`, never in `astro.config.mjs`: `<Code>` refuses a config that holds function options, which would break `<Sample>`.
- Starlight writes `data-theme="dark"` into the built HTML, so with JavaScript off the site is always dark; `tokens.css` has no `prefers-color-scheme` block on purpose (spec 0004, AC-4).
- The theme leans on Starlight's variable names and one sidebar selector; after a Starlight upgrade, check both themes by eye, since axe only catches contrast breaks.
- In an `.astro` file a line break before an inline element drops the space: write `{" "}`.
- Expressive Code adds `tabindex` to scrollable code blocks after a short delay; an axe scan that runs too early reports `scrollable-region-focusable`.
- The build reads `../contract/errors.yaml`, so after a server change to an error code, run the contract export before building the docs.
- Locally, Playwright reuses whatever already answers on port 3200; stop a stray `astro preview` first, or the tests run against an old build.
- `astro preview` detaches (so a Playwright `webServer` that starts it reports "exited early": start it yourself first, and the tests reuse it) and may reuse a preview already running for the project instead of starting yours; to test your own build while port 3200 is taken, point a temporary Playwright config at another port. Stop yours with `pnpm exec astro preview stop`, and never one another session started.

- `starlight-llms-txt` is pinned to one exact version and carries a pnpm patch (`../patches/`, empty code lines), because the `.md` route imports a source file the package does not export. A bump reads the plugin's changelog, carries the patch forward or drops it, and runs `tests/llms.spec.ts`, which checks every page against `llms-full.txt` and every sample byte for byte.
- A `<Sample>` or `<Starter>` stands on its own line at the top level of a page, never in a list item or aside, so its fence reaches the Markdown unindented (spec 0085, AC-9).

## Agent skills

- [playwright-best-practices](../.claude/skills/playwright-best-practices/): `currents-dev/playwright-best-practices-skill`, Playwright tests and axe scans
- [playwright-cli](../.claude/skills/playwright-cli/): `microsoft/playwright-cli`, driving the docs site in a browser

## Related specs

- [0001 Stack and architecture](../docs/specs/0001-stack-architecture/index.md)
- [0004 Docs site skeleton](../docs/specs/0004-docs-site-skeleton/index.md)
- [0102 Public beta](../docs/specs/0102-public-beta/index.md): `/docs/start/feedback/`, `/docs/operate/compatibility/` (its table is checked by `DocsCompatibilityTests` in the CLI's tests), and the release number and beta wording that only `.github/scripts/beta-texts.py` changes
- [0100 Landing page](../docs/specs/0100-landing-page/index.md): `/`, `src/landing/` and `tests/landing.spec.ts`
- [0006 API conventions](../docs/specs/0006-api-conventions/index.md)
- [0007 Contract pipeline](../docs/specs/0007-contract-pipeline/index.md)
- [0023 Next.js helpers](../docs/specs/0023-nextjs-helpers/index.md): the `/docs/sdks/nextjs/` page and `samples/next/`
- [0024 Console account emails](../docs/specs/0024-console-account-emails/index.md): the `/docs/start/account-emails/` page and `samples/typescript/invite-by-email.ts`
- [0025 Flutter SDK](../docs/specs/0025-flutter-sdk/index.md): the `/docs/sdks/flutter/` page and `samples/flutter/`
- [0026 Auth abuse protection](../docs/specs/0026-auth-abuse-protection/index.md): the `/docs/start/abuse-protection/` page and `samples/next/rate-limited-sign-in.ts`
- [0027 User management and labels](../docs/specs/0027-user-management-labels/index.md): the `/docs/start/users-and-labels/` page and `samples/typescript/manage-users.ts`
- [0028 Tables and migrations](../docs/specs/0028-tables-migrations/index.md): the `/docs/database/tables-and-migrations/` page and `samples/typescript/plan-and-apply-migration.ts`
- [0029 Release pipeline](../docs/specs/0029-release-pipeline/index.md): the `/docs/start/install-a-release/` page and the SDK install lines
- [0030 Permission engine and RLS](../docs/specs/0030-permission-engine-rls/index.md): the `/docs/database/permissions/` page and `samples/typescript/set-table-rules.ts`
- [0031 CLI core](../docs/specs/0031-cli-core/index.md): the CLI group (`/docs/cli/quickstart/`, `/docs/cli/reference/`) and `samples/cli/`
- [0032 Rows API](../docs/specs/0032-rows-api/index.md): the `/docs/database/rows/` page and `samples/typescript/query-rows.ts`
- [0035 MCP server v0](../docs/specs/0035-mcp-server-v0/index.md): the `/docs/start/mcp/` page and `samples/typescript/mcp-client.ts` (the official TypeScript MCP client, a dev dependency)
- [0036 Typed models and SDK queries](../docs/specs/0036-typed-models-sdk-queries/index.md): the `/docs/database/typed-queries/` page, `samples/typescript/typed-queries.ts` and `samples/dart/typed_queries.dart`
- [0038 Server transactions](../docs/specs/0038-server-transactions/index.md): the `/docs/database/transactions/` page and `samples/typescript/run-transaction.ts`
- [0039 Read only SQL console](../docs/specs/0039-read-only-sql-console/index.md): the `/docs/database/sql-console/` page and `samples/typescript/run-sql.ts`
- [0041 Buckets and files](../docs/specs/0041-buckets-files/index.md): the Storage sidebar group, the `/docs/storage/buckets-files/` page and `samples/typescript/upload-file.ts`
- [0042 Realtime connection and events](../docs/specs/0042-realtime-connection-events/index.md): the Realtime sidebar group, the `/docs/realtime/` page and `samples/typescript/realtime-subscribe.ts`
- [0044 Presence and broadcast](../docs/specs/0044-presence-broadcast/index.md): the `/docs/realtime/presence-broadcast/` and `/docs/realtime/room-rules/` pages and `samples/typescript/realtime-presence.ts`
- [0045 Resumable uploads](../docs/specs/0045-resumable-uploads/index.md): the `/docs/storage/resumable-uploads/` page, `samples/typescript/resumable-upload.ts` and `samples/dart/resumable_upload.dart`
- [0047 S3 compatible storage](../docs/specs/0047-s3-compatible-storage/index.md): the `/docs/storage/s3/` page (settings and examples only, no code sample: nothing changes in an app)
- [0049 Image transforms](../docs/specs/0049-image-transforms/index.md): the `/docs/storage/transforms/` page and `samples/typescript/transform-images.ts`
- [0046 Resume after reconnect](../docs/specs/0046-realtime-resume/index.md): the `/docs/realtime/resume/` page and `samples/typescript/realtime-resume.ts`
- [0050 Realtime console](../docs/specs/0050-realtime-console/index.md): the `/docs/realtime/console/` page and `samples/typescript/realtime-inspector.ts`
- [0051 File column link](../docs/specs/0051-file-column-link/index.md): the `/docs/storage/file-columns/` page and `samples/typescript/file-column.ts`
- [0052 Storage console](../docs/specs/0052-storage-console/index.md): the `/docs/storage/console/` page and `samples/typescript/storage-browse.ts`
- [0053 Function sandbox and executor](../docs/specs/0053-function-sandbox-executor/index.md): the `/docs/start/function-sandbox/` page (settings, gVisor and the residual risks, no code sample: the sandbox has no public API yet)
- [0054 Email sending and topics](../docs/specs/0054-email-sending-topics/index.md): the `/docs/email/sending/` and `/docs/email/topics/` pages in Start here, `samples/typescript/send-topic-email.ts` and `samples/dart/email_topics.dart`
- [0055 Function runtimes and builds](../docs/specs/0055-function-runtimes-builds/index.md): the Functions sidebar group, the `/docs/functions/runtimes-and-builds/` page, `<Starter>` and `samples/typescript/build-function.ts`
- [0056 Email templates, scheduling and log](../docs/specs/0056-email-templates-scheduling-log/index.md): the `/docs/email/templates/` and `/docs/email/scheduling/` pages, `samples/typescript/send-template-email.ts` and `schedule-email.ts`
- [0058 Webhook retries, log and replay](../docs/specs/0058-webhook-retries-log-replay/index.md): the Retries, delivery log, Replay and recover, Test events and keeps failing sections of `/docs/webhooks/` and `samples/typescript/replay-webhook.ts` (it calls the API with `fetch`, since `@orvano/management` is never published)
- [0059 Local dev stack](../docs/specs/0059-local-dev-stack/index.md): the `/docs/cli/local-dev/` page and `samples/typescript/local-dev-inbox.ts` (it runs `orvano dev status --json` and reads Mailpit's API)
- [0060 Function deployments and secrets](../docs/specs/0060-function-deployments-secrets/index.md): the `/docs/functions/deployments-and-secrets/` page and `samples/typescript/deploy-function.ts` (it calls the API with `fetch`, since `@orvano/management` is never published)
- [0062 HTTP triggers and direct calls](../docs/specs/0062-http-triggers-direct-calls/index.md): the `/docs/functions/calling-functions/` page, `samples/typescript/call-function.ts` and `function-calls-api.ts`
- [0064 Event and cron triggers](../docs/specs/0064-event-cron-triggers/index.md): the `/docs/functions/triggers/` page and `samples/typescript/function-trigger-handler.ts`
- [0066 GitHub App and push deploys](../docs/specs/0066-github-app-push-deploys/index.md): the `/docs/functions/github-deploys/` page (its `#deploy-from-ci` anchor is linked from the console) and `samples/typescript/github-link.ts` (it calls the API with `fetch`, since `@orvano/management` is never published)
- [0061 Approval queue](../docs/specs/0061-approval-queue/index.md): the `/docs/start/approvals/` page and `samples/typescript/approvals.ts` (an agent polling its approval with `fetch`)
- [0063 OAuth sign in for agents](../docs/specs/0063-oauth-sign-in-for-agents/index.md): the `/docs/start/mcp-oauth/` page and `samples/typescript/mcp-oauth.ts` (discovery, registration and PKCE by hand with `fetch`, then the MCP SDK client)
- [0070 Full CLI command set](../docs/specs/0070-full-cli-command-set/index.md): the CLI pages `/docs/cli/projects-and-keys/`, `/docs/cli/storage/`, `/docs/cli/logs/`, the generated `/docs/cli/commands/` and `samples/cli/bodies/bucket.json`
- [0067 MCP full tool set](../docs/specs/0067-mcp-full-tool-set/index.md): the grouped tool tables on `/docs/start/mcp/`, the delete kinds on `/docs/start/approvals/` and `samples/typescript/mcp-explain-error.ts`
- [0069 MCP resources and prompts](../docs/specs/0069-mcp-resources-prompts/index.md): the `/docs/start/mcp-resources-prompts/` page and `samples/typescript/mcp-resources-prompts.ts`; the server embeds every page and sample (the Ai module's docs pack), so a page may use no component but `<Sample>` and `<Starter>`, and a tag never spans lines (`DocsPackTests`)
- [0071 Unified logs page](../docs/specs/0071-unified-logs-page/index.md): The Logs page section of `/docs/start/logs/` (no sample: the console calls only `log.list` and `log.explain`, which the page's API samples already show)
- [0072 Local MCP](../docs/specs/0072-local-mcp/index.md): the `/docs/start/local-mcp/` page (per editor setup for `orvano mcp`) and `samples/typescript/local-mcp.ts` (the official TypeScript MCP client over stdio)
- [0073 C# SDK](../docs/specs/0073-csharp-sdk/index.md): the `/docs/sdks/csharp/` page, the C# section of `/docs/database/typed-queries/` and `samples/csharp/`
- [0075 Config as code](../docs/specs/0075-config-as-code/index.md): the `/docs/cli/config-as-code/` page, `samples/cli/config/orvano.json` and the `/schema/orvano.json` route
- [0080 AI console pages](../docs/specs/0080-ai-console-pages/index.md): the `/docs/start/ai-console/` page and `samples/typescript/agent-activity.ts` (it runs `orvano agent-activity list --json --via mcp`)
- [0082 Next.js SSR sites](../docs/specs/0082-nextjs-ssr-sites/index.md): the `/docs/sites/nextjs/` page after Static sites in the sidebar, `sites` on `/docs/start/logs/`, and `samples/typescript/deploy-nextjs-site.ts` (it calls the API with `fetch`)
- [0076 Static sites and deployments](../docs/specs/0076-static-sites-deployments/index.md): the Sites sidebar group, the `/docs/sites/static-sites/` page, `samples/typescript/deploy-site.ts` (it calls the API with `fetch`, since `@orvano/management` is never published) and the wildcard DNS lines of `/docs/start/install-a-release/`
- [0090 Sites console and agent tools](../docs/specs/0090-sites-console-agent-tools/index.md): the `/docs/sites/console/` page after Deploys from GitHub, the site tools on `/docs/start/mcp/`, the site delete on `/docs/start/approvals/` and `samples/typescript/mcp-deploy-site.ts` (the MCP client deploying inline files)
- [0079 Project init and templates](../docs/specs/0079-project-init-templates/index.md): the `/docs/cli/init/` page ("Start a project") and `samples/cli/init/mcp.json`, which `AgentFilesTests` compares with what `init` writes
- [0078 Skills pack](../docs/specs/0078-skills-pack/index.md): the `/docs/start/skills/` page and `samples/typescript/mcp-get-skill.ts`; every TypeScript sample a skill shows must equal a file here (`SkillPackTests`)
- [0085 Machine readable docs](../docs/specs/0085-machine-readable-docs/index.md): `llms.txt` and its siblings, the `.md` pages, the inline checks and the `/docs/start/docs-for-agents/` page with `samples/typescript/read-docs-as-markdown.ts`
- [0091 Setup check](../docs/specs/0091-setup-check/index.md): the `/docs/start/setup-check/` page (a section per check, a row per reason, which a test checks against the spec's reasons table) and its CLI sample `samples/typescript/setup-check.ts`
- [0088 Command palette](../docs/specs/0088-command-palette/index.md): the `/docs/start/command-palette/` page (no code sample: the palette has no API), whose action table a test checks against `console/src/palette/actions.ts`
- [0093 Metrics and tracing export](../docs/specs/0093-metrics-tracing-export/index.md): the `/docs/start/monitoring/` page after Check your server and `samples/typescript/requests-per-project.ts` (it reads `/metrics` with `fetch`, since the metrics port is no API)
- [0092 Backups and restore](../docs/specs/0092-backups-restore/index.md): the Operate sidebar group with `/docs/operate/backups/`, the backup tools on `/docs/start/mcp/`, the palette rows and `samples/typescript/project-backup.ts` (it calls the API with `fetch`)
- [0095 Upgrades and update notice](../docs/specs/0095-upgrades-update-notice/index.md): `/docs/operate/upgrades/` after Backups and restore, the new CLI codes on `/docs/cli/reference/` and `samples/typescript/update-status.ts` (it calls the API with `fetch`)
- [0096 Supply chain hardening](../docs/specs/0096-supply-chain-hardening/index.md): the `/docs/operate/verify-a-release/` page after Upgrades (inline bash only: its commands are run for real by the release's `Fresh server check`, and `release-test.sh` checks its identity, issuer and `gh` flags against the workflow)
- [0099 Docs site complete](../docs/specs/0099-docs-site-complete/index.md): the sidebar's groups, the generated API reference, search and link tests, `/docs/start/first-app/` with `samples/typescript/first-app/` and `samples/cli/first-app/`, and `/docs/operate/settings/`. The site is live, and the workflow `Website` publishes `main` to it (spec 0103)
- [0104 First app fixes](../docs/specs/0104-first-app-fixes/index.md): the type check step of `/docs/start/first-app/`, whose `samples/typescript/first-app/tsconfig.json` `samples:check` compiles with and `scripts/first-app-types.test.mjs` proves finds a misspelled column
- [0040 Private alpha gate](../docs/specs/0040-private-alpha-gate/index.md): the `/docs/start/known-gaps/` page; add every unfixed problem a gate run finds there

_Drafted by /audit from the repo, worth a quick human pass. Edit freely: once a line stops matching this draft, later runs treat it as curated and will flag rather than overwrite it._
