# Console

## Overview

The Orvano dashboard, npm package `@orvano/console` (private): a Next.js 16 static export with React 19 and Tailwind 4, served by `orvano` at `/console`. It talks to Orvano only through the public API, via the TypeScript SDK: the generated `@orvano/management` services on the `orvano` package's `createTransport` (spec 0019), in `src/lib/api/`. shadcn/ui (Radix, `radix-nova`), TanStack Query, next-themes, React Hook Form and Zod came with the console shell (feature 5, spec 0003).

## Key files

| File | Owns |
|---|---|
| `next.config.ts` | A phase function: `output: "export"` for builds only; `basePath: "/console"`, `trailingSlash: true`, unoptimized images; in `next dev` only, a rewrite of `/v1/:path*` to `ORVANO_API_URL` (`basePath: false`) and `skipTrailingSlashRedirect` |
| `src/app/layout.tsx` | Root layout: fonts, providers, `%s · Orvano` title template, skip link, `SessionGate` |
| `src/app/(console)/layout.tsx` | The signed in frame (`ConsoleShell`): top bar with the account menu, rail slot, `main#main` |
| `src/app/(entry)/` | `/console/setup/`, `/console/sign-in/` and `/console/invite/` (spec 0011), `/console/forgot-password/` and `/console/reset-password/` (spec 0024), `/console/device/` (the CLI sign in approval, spec 0031), `/console/unsubscribe/` (spec 0054: reads the token from the URL fragment, calls the anonymous `emailUnsubscribe` service from `transport.ts`, never `management`) under their own layout (no rail, no drawer); not rail destinations, so they set their own title |
| `src/lib/api/` | `transport.ts`: the SDK's `createTransport` on the page's own origin (`url: "/"`, `credentials: "same-origin"`, `retries: 0`, the default 30 second timeout) with a credential that adds `Orvano-Csrf` to every `POST`, `PATCH` and `DELETE`, wrapped so each failed call runs `noticeFailure` before it rethrows; it exports `management` (`createManagementServices`). `client.ts`: the CSRF token, `isSignedOut`, `isUnreachable`, the signed out and access changed handlers, `waitInWords`. Types come from `@orvano/management` and errors from `orvano` (`OrvanoApiError`), never hand written (spec 0019) |
| `src/auth/` | `SessionGate`, the session and setup queries (`session.ts`, `safeNext`), `AccountMenu`, `ChangePasswordDialog`, the entry form parts, `useRole()` and `hasRole()` (`roles.ts`), `RoleChangeNotice` |
| `src/members/` | The Members page (spec 0011): the member table with admin controls, the invite and link dialogs, pending invitations |
| `src/projects/` | The Projects page (spec 0012): project cards, the New project dialog, and the project queries and changes (`useProjectsQuery`, `useProject`, `createProject`, `renameProject`, `deleteProject`, `nameSchema`) |
| `src/project-settings/` | The project Settings page (spec 0012): General (rename), Platforms (the list, the platform dialog, `platforms.ts`), Members (read only) and Delete project (typed name); spec 0013 adds API keys (`api-keys.ts` with the scope list that mirrors `ApiScopes`, the create and roll dialogs and the secret view) between Platforms and Members; spec 0026 adds `auth.forward_client_ip` to the create dialog apart from the service scopes, exclusive both ways and left out of "Select all" (`workScopes`, `forwardScope`); spec 0016 adds Signing keys (`signing-keys.ts`, `signing-keys-section.tsx`, `rotate-key-dialog.tsx`, with the revoke dialog) between API keys and Members; spec 0033 adds Agent tokens (`agent-tokens.ts`, `agent-tokens-section.tsx`, `agent-token-dialog.tsx`, reusing the API key secret view) between API keys and Signing keys |
| `src/audit-log/` | The Audit log page (spec 0014): every filter in the page address (`filters.ts`, Zod, the API's parameter names plus `range`), the TanStack infinite list that fixes a relative range to one `occurred_from`, the five column table, the filter bar with "More filters", and the side sheet opened by `?event=aud_…`; project names come from `useAllProjects()` in `src/projects/projects.ts`, which walks every page of projects |
| `src/instance-settings/`, `src/auth-email/` | Spec 0017: the Instance settings page and its Email section (`smtp.ts`, save, the test email with the SMTP server's answer, remove); the project Auth page with Email templates (the four tabs, live preview from `render.ts`, save, reset, test) and Recent emails (`emails.ts`, the infinite list with "Load more") |
| `src/auth-security/` | Spec 0026: the project Auth Security page at `/console/project/auth/security/` (the seven limits, the sign in lock, the password rules; Save sends only changed fields, Reset sends `null` for one row and moves focus to that row's first field); `security.ts` holds the query and the save. `src/auth-email/auth-tabs.tsx` is the Auth tab strip every Auth page renders |
| `src/users/`, `src/sign-in-methods/` | Spec 0027: the Auth tabs are Users (the landing route `/console/project/auth/`, search and label filter), Sign in methods (`/console/project/auth/sign-in-methods/`, the method and sign up switches and the Google and Apple provider cards) and Emails (moved to `/console/project/auth/emails/`), then Security (`authNav` in `src/shell/nav.ts`); the user page `/console/project/auth/user/?id=` (`authUserPage`, not a tab) has the edits, block, sessions, identities and delete |
| `src/database/` | Spec 0034: the Database area under `/console/project/database/` (`DatabaseFrame` with the Tables panel and the page's status and alert regions; the landing; the Schema, Permissions and Indexes tabs at `schema/`, `permissions/`, `indexes/` with `?table=`, from `databaseTabs` in `src/shell/nav.ts`; the Migrations page with its sheet at `?migration=mig_…`). `schema.ts` is the one `schema.get` query every part reads; `operations.ts` builds the typed operations and their descriptions; `review/` holds the migration review (`useMigrationFlow`: plan, review, Test run, apply, Plan again, discard on Cancel) that every change goes through. Spec 0037 adds the Rows tab: `database-route.tsx` renders `rows/` on the landing route when `?table=` is set (Rows first in `databaseTabs`, and table links open it); `rows/` holds the grid (`rows-tab.tsx`, `RowsGrid` with the cursor stack, remounted by table, filter, sort and page size), `rows.ts` (queries, `gridSelect` with keyed relation expansions, the display column rule), `filter.ts` (the API's own `filter` and `sort` strings, built and parsed, kept in the address), `values.ts` (each type's field check), the row sheet (`row-sheet.tsx`, `row-fields.tsx`, `row-errors.ts`, open by `?row=`), `relation-picker.tsx` (cmdk Command in a Popover) and `delete-rows.ts` (one delete per row, in order); `stats.ts` and `estimate.tsx` show the panel's and landing's estimated row counts from `schema.stats`. Spec 0039 adds `sql/` at `/console/project/database/sql/` (linked under Migrations in the Tables panel for developers and admins): `sql.ts` (`runSql`, the row limits, the editor text per project in `sessionStorage`, the live region summary), `sql-page.tsx`, `results-grid.tsx`, `value-dialog.tsx` and `sql-error.tsx`; a viewer gets a note and no editor. Spec 0051 adds file columns: `buckets.ts` (`useBucketNames`, the bucket choices of the column dialogs), the `FileValue` cell in `rows/cells.tsx` (the ID, then Open in a new tab or No link), the `fil_` check in `rows/values.ts` and the delete dialogs' file note (`fileDeleteNote` in `rows/rows.ts`) |
| `src/realtime/` | Spec 0044: the Realtime page at `/console/project/realtime/` (`realtime-page.tsx`) with its Room rules section (`room-rules-section.tsx`: the table, the default line, a confirmed delete; read only for viewers), the add and edit dialog (`room-rule-dialog.tsx`) and `room-rules.ts` (the infinite query, the three changes through `management.roomRule`, the Zod schema and the principal list helpers). Spec 0050 puts Connections (`connections-section.tsx`, `stats.ts`: every role, counted again every 5 seconds while the tab is visible) and Live events (`inspector-section.tsx`, `inspector.ts`: `useInspector`, the read loop with pause, resume, clear, stop, the 500 row cap, the hidden tab wait and the busy and expired states; `channel.ts`, the socket's channel grammar; `inspector-table.tsx`; `event-sheet.tsx`; developers and admins only, viewers get a note) above Room rules |
| `src/storage/` | Spec 0052: the Storage area under `/console/project/storage/` (`StorageFrame` with the Buckets panel; the landing; `?bucket=` opens the Files tab, with the Rules and Settings tabs at `rules/` and `settings/` from `storageTabs` in `src/shell/nav.ts`; `BucketPage` is every bucket tab's frame with its not found and load failed states). `files/` holds the browser: `browse.ts` (the `bucket_file.browse` infinite query, 100 a page, with `thumbnail=320`), the list and grid (`entry-views.tsx`, the view kept per browser), the thumbnail loader (at most 2 at once, near the viewport, a folder read again once when links near expiry), the file sheet at `?file=` (`file-sheet.tsx`, `preview.tsx`, `link-actions.tsx`: Download, Copy link with the read only field fallback), Edit, Replace and the deletes (`delete-files.ts`, one at a time in order, a `404` counted as deleted). `uploads/` holds the module level queue (`queue.ts`, at most 3 at once, tus above 10 MiB through `uploads` and `tusSend` in `src/lib/api/transport.ts`), the resume addresses in `sessionStorage` (`resume.ts`, keyed by project, bucket, name, size and last modified time), the drop zone and folder walk (`drop-zone.tsx`, `drop.ts`) and the tray (`upload-tray.tsx`, mounted in the project layout so uploads go on across project pages; a sign out or a `401` empties it). `src/components/rules/rules-editor.tsx` is the rules editor the Rules tab and the Database Permissions tab share |
| `src/email/` | Spec 0054: the project Email page under `/console/project/email/` with the Send, Topics (`topics/`) and SMTP (`smtp/`) tabs from `emailTabs` in `src/shell/nav.ts`: `send-tab.tsx` and `recent-sends.tsx` (send to a topic or users, the confirm that names the count, the server's limit and SMTP refusals), `topics-tab.tsx`, `topic-dialog.tsx` and `subscribers-sheet.tsx` (create, edit only changed fields, delete, a topic's subscribers with remove), `project-smtp-tab.tsx` (the project's own SMTP settings, admin only to change); `sends.ts`, `topics.ts` and `project-smtp.ts` hold the queries. Spec 0056 adds the Templates (`templates/`) and Log (`log/`) tabs and the editor page `/console/project/email/template/?key=` (`emailTemplatePage`, not a tab, marks Templates current): `templates-tab.tsx`, `template-dialog.tsx` (key and name only; a new template starts with a starter text), `template-editor.tsx` (save only changed fields, Send test to me on the saved version, confirmed delete), `templates.ts`; `variables.ts` mirrors the server's variable rules (built in names, `[name]` placeholders, the not a variable warning) for the editor and the composer; `variable-inputs.tsx`, `email-preview.tsx` (the shared debounced preview, a sandboxed iframe) and `leave-guard.tsx` (asks before leaving unsaved changes, links and unload); the Send tab picks Write or Use a template and Send now or Schedule (browser time zone, named in the confirm), and Recent sends has Cancel (developers, scheduled only) and View log; `log-tab.tsx` and `messages.ts` keep the status, source, user and send filters in the page address and drop one they cannot read with a notice |
| `src/webhooks/` | Spec 0057: the Webhooks page at `/console/project/webhooks/` (`webhooks-page.tsx`: the list with the last delivery in words, read only for viewers), `webhook-dialog.tsx` (add and edit, the event picker from `webhook_event_type.list` in `event-picker.tsx` plus free patterns, the secret shown once through `ApiKeySecret`), `rotate-dialog.tsx` (the grace choice, then the new secret once) and `webhooks.ts` (queries, changes, the Zod schema, `deliveryText`). Spec 0058 adds `deliveries.tsx` (the deliveries view at `?webhook=`: the status filter in the address, the message list, the message sheet with every try's request and answer and Replay, Recover failed with its period dialog, Send test event, which opens the sheet on the new message and follows it until it ends) and `off-banner.tsx` (the turned itself off banner with Turn on); `useMessageQuery` refetches every 2 seconds while `pending` and every 15 while `retrying` |
| `src/ai/approvals/`, `src/shell/approvals-badge.tsx` | Spec 0061: the Approvals page at `/console/project/ai/approvals/` (`approvals-page.tsx`: pending cards in `approval-card.tsx` with the confirm and reject dialogs in `decision-dialogs.tsx`, Recent decisions in `recent-decisions.tsx`, buttons only for developers and up; a decision answers in a status line and moves focus to the heading, a `409` refetches the list) and `approvals.ts` (queries, changes, the Zod note rule); the top bar badge counts `approval.count_pending` inside a project and hides at 0 |
| `src/app/globals.css` | Tailwind entry: imports the tokens, the dark variant, the shadcn mapping onto tokens, the reduced motion rule |
| `src/styles/tokens.css` | Generated from `docs/design/design-system/tokens.json` by `scripts/tokens.mjs`; never edit by hand |
| `src/shell/nav.ts` | Every rail destination (label, title, icon, route, description, milestone, and an optional `minRole` that hides it from lower roles); rails, drawer, stubs and titles read it |
| `src/shell/project-id.ts` | `useProjectId()`, `projectHref()` and `projectIdPattern` (the real ID format, spec 0012) for `?project=` project addresses |
| `src/shell/local-dev-badge.tsx` | Spec 0059: the "Local dev" badge and the Inbox link (`/mail/`, a plain link outside the base path), in the top bar and `EntryFrame`, shown only when `useLocalDev()` (`src/auth/session.ts`, its own `["local-dev"]` query on `GET /v1/setup`) says `local_dev`; tests set it with `api.localDev()` |
| `src/shell/project-guard.tsx` | The guard in `src/app/(console)/project/layout.tsx`: reads `GET /v1/projects/{id}` and sends a malformed or missing project to `/console/` without a history entry (spec 0012) |
| `src/components/ui/` | shadcn/ui components, adjusted to the tokens after `shadcn add` |
| `src/app/(console)/kit/` | `/console/kit/`, every base component and state; not linked from the rails |
| `scripts/check-colours.mjs` | Fails `lint` on any raw colour in `src/` outside `tokens.css` |
| `scripts/serve-export.mjs` | Serves `out/` at `/console` with the host's rules, for Playwright and for looking at a build |
| `tests/fixtures.ts` | The Playwright `test` with an automatic `api` mock (`ApiMock`) for `/v1/setup`, `/v1/account/session` (an admin), `/v1/members`, `/v1/projects` and `/v1/projects/{id}` (one `sampleProject`) and `/v1/platforms`, `/v1/api_keys`, `/v1/signing_keys` and `/v1/audit_events` (empty), and `/v1/auth/security_settings` (`sampleSecurity`, spec 0026), `GET /v1/db/schema` (`emptySchema`), `GET /v1/db/schema/stats` (no tables, spec 0037), `GET /v1/realtime/room_rules` (empty) and `GET /v1/realtime/stats` (`zeroStats`, spec 0050) `GET /v1/storage/buckets` (empty, spec 0051), `GET /v1/email/templates` (empty, spec 0056), `GET /v1/webhooks` (empty) and `GET /v1/webhooks/event_types` (`sampleEventTypes`, spec 0057) and `GET /v1/db/migrations` (empty; `sampleSchema`, `sampleMigration`, `column()` and `table()` build others, spec 0034), signed in by default; each recorded request also keeps its query string in `search`, and an answer set under `"<METHOD> <path>?<query>"` wins over the plain key for that query. `tests/rows.ts` holds the Rows tab helpers (`rowsSchema` with a column of every type, `recipe()`, `answerRecipes`, `lastQuery`); `tests/storage.ts` the Storage helpers (`bucket()`, `storedFile()`, `folder()`, `fileEntry()`, `answerBucket`, `filesPath`) and `tests/uploads.ts` a tus server (`TusMock`, with hooks to fail, hold or slow a request) |

## Commands

```bash
pnpm --filter @orvano/console dev
pnpm --filter @orvano/console build   # writes the static site to console/out
pnpm --filter @orvano/console tokens  # regenerate src/styles/tokens.css after tokens.json changes
pnpm --filter @orvano/console lint    # token check, colour check, then ESLint
pnpm --filter @orvano/console test:e2e  # Playwright and axe against console/out (build first)
```

## Conventions

- Look and feel come from `docs/design/design-system/` (`tokens.css` plus its README, which says how to map tokens onto shadcn/ui variables). Reference screens are in `docs/design/mockups/` (projects, approval queue, table editor, setup check). Do not invent hues.
- Use shadcn/ui components and their semantic color classes (`bg-primary`, `text-muted-foreground`), never raw palette classes.
- Static export only: no server components that fetch at request time, no route handlers, no middleware. Data loads in the browser through the SDK and TanStack Query.
- Folder by feature under `src/`; every screen meets WCAG AA (keyboard reachable, visible focus, AA contrast, labelled controls, status never shown by color alone).
- TypeScript `strict`, no `any`.
- Colours only through the shadcn names (`bg-primary`) or the token names (`bg-surface-subtle`, `text-ink-muted`); `lint` rejects hex values, colour functions with literals, palette classes and `text-white` or `bg-black`. Text on a `-subtle` background uses `brand-ink` or `ink`, never the strong colour (contrast).
- Project pages read the project from `?project=` (spec 0003): build every project link with `projectHref(route, id)`, and wrap anything that calls `useProjectId()` in Suspense (it uses `useSearchParams`). Project pages sit under `src/app/(console)/project/`, whose layout guards the id. A call that acts in a project passes `{ project }` in its call options (`management.platform.create(body, { project })`), which sends `Orvano-Project` (spec 0012); a project page test opens `sampleProject.id` from the fixtures.
- A new page exports `metadata.title` from its `nav.ts` entry; a page that replaces a stub changes its own `nav.ts` entry only.
- After `shadcn add`, adjust the component to the tokens (36px and 32px heights, `radius-md`, the 2px brand focus ring with offset, `shadow-popover` only on floating parts, `bg-overlay` for scrims), then check it on `/console/kit/` in both themes.
- A schema change never applies straight from a form: the dialog builds operations and hands them to `useMigrationFlow` (`src/database/review/`), which plans, shows the review (change lines, warnings, numbered SQL, typed names from the plan's `confirm`) and applies; Cancel discards the plan. While a plan or apply runs the dialog and the review ignore Escape, the overlay and Cancel (spec 0034).
- The Rows tab sends rows only through the `table_row.*` twins with the API's own `filter`, `sort` and `select` strings, and keeps `filter`, `sort` and `row` in the page address (spec 0037); a value the console cannot read from the address is dropped with a notice, never repaired.
- Every sheet and dialog has a title and a description (visually hidden where the design shows none). A sheet opened without a `SheetTrigger` returns focus itself through `onCloseAutoFocus`.
- `ConfirmDialog` takes `cancelLabel` when "Cancel" would read as the action itself ("Keep it" beside "Cancel send", spec 0056).
- A dialog opened from state, not a `DialogTrigger`, gives focus back to the control that opened it through `onCloseAutoFocus` (WCAG 2.4.3), or to a nearby control when that one is gone; `ConfirmDialog` takes `onCloseAutoFocus` for this.
- A secret shown once (a new API key) lives in the dialog's state only: its mutation uses `gcTime: 0`, nothing writes it to the query cache or browser storage, and while it shows only "Done" closes the dialog.
- Every page needs a session except the `(entry)` pages (spec 0010); `/console/invite/` is reached signed in or out and the gate never redirects it (spec 0011), and so are the forgot and reset password pages (spec 0024) and the unsubscribe page (`unsubscribeRoute` in `isOpenPath`, spec 0054). A new signed in page goes under `src/app/(console)/`; the root layout no longer holds the top bar or the rail. Call the API only through `management` from `src/lib/api/transport.ts`, never a bare `fetch`.
- Show or hide controls by role with `hasRole(useRole(), minimum)`; the server checks every call anyway, and a `403` `auth.role_required` or `auth.forbidden` makes the console transport read the session again (spec 0011).
- Playwright tests import `test` and `expect` from `tests/fixtures.ts`, not `@playwright/test`, so `/v1/setup` and `/v1/account/session` are mocked and the page stays signed in; set other answers through the `api` fixture.

## Gotchas

- Every URL is under `/console`; links must go through Next's `Link` or `basePath` aware helpers, not hand written absolute paths.
- Project addresses use the query string (`/console/project/database/?project=prj_…`), not a path segment, because a static export cannot prerender every project id.
- Run Prettier from the repo root (`pnpm exec prettier --write console`): run from `console/` it misses the root `.prettierignore` and reformats `AGENTS.md` and the generated `tokens.css`.
- On a page reachable signed out (the invite page), read the session from the cache with `getQueryData(sessionKey)`, never `useSession()`: a second observer fetches the errored session query again, which sends the gate back to loading and unmounts the page in a loop.
- After a `401`, reset the session query (`resetQueries`), never invalidate it: an invalidated query keeps the old session when the read fails, so the gate stays signed in and every page that mounts reads the session again until the rate limit answers `429` (spec 0052 verify).
- `next dev` appends a "This is NOT the Next.js you know" block to this file and adds it back on every run; leave it committed.
- Locally, Playwright reuses whatever already answers on port 3100, so a running `orvano` host on 3100 gets tested instead of `serve-export.mjs`.
- `pnpm dev` alone has no API: the `/v1` rewrite exists only when `ORVANO_API_URL` is set, which the AppHost does (and sets `Auth__AllowedOrigins__0` to the dev server). Run the AppHost to sign in locally.

## Agent skills

- [shadcn](../.claude/skills/shadcn/): `shadcn-ui/ui`, adding, composing and theming shadcn/ui components
- [playwright-cli](../.claude/skills/playwright-cli/): `microsoft/playwright-cli`, driving the console in a browser and writing Playwright tests
- [nextjs-app-router-patterns](../.claude/skills/nextjs-app-router-patterns/): `wshobson/agents`, App Router layouts and routing (its server rendering advice does not apply to a static export; spec 0003 wins)
- [tailwind-4-docs](../.claude/skills/tailwind-4-docs/): `Lombiq/Tailwind-Agent-Skills`, Tailwind 4 utilities, `@theme` and variants
- [tanstack-query](../.claude/skills/tanstack-query/): `tanstack-skills/tanstack-skills`, browser data loading and caching
- [react-hook-form](../.claude/skills/react-hook-form/): `pproenca/dot-skills`, forms with the Zod resolver
- [zod](../.claude/skills/zod/): `pproenca/dot-skills`, schemas and validation
- [playwright-best-practices](../.claude/skills/playwright-best-practices/): `currents-dev/playwright-best-practices-skill`, Playwright tests and axe scans

MCP servers: Playwright (recommended, `claude mcp add playwright npx @playwright/mcp@latest`) · Next.js DevTools (recommended, `vercel/next-devtools-mcp`)

## Related specs

- [0001 Stack and architecture](../docs/specs/0001-stack-architecture/index.md)
- [0003 Console shell and design foundation](../docs/specs/0003-console-shell-design-foundation/index.md)
- [0010 Instance admin and console sign in](../docs/specs/0010-instance-admin-console-sign-in/index.md)
- [0011 Members and roles](../docs/specs/0011-members-roles/index.md)
- [0012 Projects and platforms](../docs/specs/0012-projects-platforms/index.md)
- [0013 API keys](../docs/specs/0013-api-keys/index.md)
- [0014 Audit log](../docs/specs/0014-audit-log/index.md)
- [0016 Sessions and tokens](../docs/specs/0016-sessions-tokens/index.md)
- [0017 SMTP and auth emails](../docs/specs/0017-smtp-auth-emails/index.md)
- [0019 TypeScript SDK core](../docs/specs/0019-typescript-sdk-core/index.md)
- [0024 Console account emails](../docs/specs/0024-console-account-emails/index.md)
- [0026 Auth abuse protection](../docs/specs/0026-auth-abuse-protection/index.md)
- [0027 User management and labels](../docs/specs/0027-user-management-labels/index.md)
- [0031 CLI core](../docs/specs/0031-cli-core/index.md): the `/console/device/` approval page
- [0034 Schema, permissions and migrations pages](../docs/specs/0034-schema-pages/index.md): the Database area
- [0037 Table editor](../docs/specs/0037-table-editor/index.md): the Rows tab, the row sheet and the estimated counts
- [0039 Read only SQL console](../docs/specs/0039-read-only-sql-console/index.md): the SQL console page
- [0044 Presence and broadcast](../docs/specs/0044-presence-broadcast/index.md): the Room rules section of the Realtime page
- [0050 Realtime console](../docs/specs/0050-realtime-console/index.md): the Connections and Live events sections of the Realtime page
- [0051 File column link](../docs/specs/0051-file-column-link/index.md): file cells with Open or No link, the bucket and row delete choices for file columns
- [0052 Storage console](../docs/specs/0052-storage-console/index.md): the Storage area, its uploads and the shared rules editor
- [0057 Webhook endpoints and signed delivery](../docs/specs/0057-webhook-endpoints-signed-delivery/index.md): the Webhooks page
- [0058 Webhook retries, log and replay](../docs/specs/0058-webhook-retries-log-replay/index.md): the deliveries view, the message sheet, replay, recover, test events and the off banner
- [0054 Email sending and topics](../docs/specs/0054-email-sending-topics/index.md): the Email page's Send, Topics and SMTP tabs and the unsubscribe page
- [0056 Email templates, scheduling and log](../docs/specs/0056-email-templates-scheduling-log/index.md): the Templates and Log tabs, the template editor, template and scheduled sends, Cancel and View log
- [0059 Local dev stack](../docs/specs/0059-local-dev-stack/index.md): the Local dev badge
- [0061 Approval queue](../docs/specs/0061-approval-queue/index.md): the Approvals page and the top bar badge

_Drafted by /audit from the repo, worth a quick human pass. Edit freely: once a line stops matching this draft, later runs treat it as curated and will flag rather than overwrite it._

<!-- BEGIN:nextjs-agent-rules -->

## This is NOT the Next.js you know

This version has breaking changes — APIs, conventions, and file structure may all differ from your training data. Read the relevant guide in `node_modules/next/dist/docs/` (resolved from this file's directory; in monorepos the `next` package may not be visible from the repo root) before writing any code. Heed deprecation notices.

This block is written and re-added by `next dev` — verify at `node_modules/next/dist/server/lib/generate-agent-files.js`. Removing it from a diff only re-creates the uncommitted change; committing it with your work keeps the tree clean.

<!-- END:nextjs-agent-rules -->
