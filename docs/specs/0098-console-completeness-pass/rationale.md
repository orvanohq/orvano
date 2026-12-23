# 0098. Console completeness pass: rationale

## Context

The console's pages were built with their features (specs 0003 to 0095), then moved to Vite and regrouped (spec 0074). The scope asks for a last pass before the public beta: every v1 page there, a read only console for viewers, states that follow the design system, keyboard and contrast checks, and browser tests over the main flows. Spec 0075 left the console its `orvano.json` export, and spec 0003 left it two follow ups: the Firefox and WebKit projects, and `border-strong` at 3:1.

The pass began with an inventory on 2026-12-22 (commit `cd81a4bb`), made in two ways: a probe that walked every entry of `pages.ts` as three roles in three states (with data, every read failing, every read held; 285 runs on Chromium), and a read of every area's code against the design system, the contract's roles and the specs. The whole suite also ran on Firefox.

What the probe found:
- No page error, and **no role on any page sends a request the server would refuse**. The role checks in the console match `x-orvano-role` in the contract.
- 15 pages have no `h1` while their main read is held or has failed.
- Two label mismatches and one group of duplicate landmarks; no other axe finding with the WCAG tags.
- On Firefox, 953 of 1,100 tests passed. Not one of the 147 failures was the console's: 53 asked for a clipboard permission only Chromium has, and 94 were Playwright's Firefox build crashing, nearly always as axe was injected.

## Options considered

### The shape of the pass

| Option | For | Against |
|---|---|---|
| **Fix in place with shared parts and a page walk** (chosen) | Fixes each repeating gap once; the walk keeps it fixed | Touches many files in one change |
| Fix each place on its own, no shared parts | Small local changes | 40 lists with their own Load more drift again within a month |
| Rebuild the pages on one page framework | The strongest guarantee | A rewrite of working screens before a beta |

### Where the export is built

| Option | For | Against |
|---|---|---|
| **In the browser, a port of `ConfigExport`** (chosen, settled by spec 0075) | No new endpoint, role check or scope; reads what the person may read | Two builders to keep equal, held by one fixture |
| A server endpoint that returns the file | One builder | Spec 0075 decided config as code adds no server operation |
| Tell people to use the CLI | No work | The scope asks for the button |

### Escaping

`JSON.stringify` is not byte equal: .NET escapes non BMP characters, no break spaces and thousands of undefined code points. Building the table from JavaScript's Unicode properties would follow the browser's Unicode version, not .NET's, so two people could get two files. A fixed table checked against the encoder gives everyone one file.

### Browsers in CI

| Option | For | Against |
|---|---|---|
| **The whole suite on three browsers, axe on Chromium** (chosen) | No list of "important" tests to keep; the suite nearly passes today | Six jobs instead of one |
| A tagged subset on Firefox and WebKit | Fewer minutes | The untested part is where the bugs are |
| Chromium only | Nothing to do | Spec 0003 owes it, and Safari users are self hosters too |

axe crashes Playwright's Firefox build, and its rules read the DOM and computed styles, so a second browser adds little.

## Rationale

The gaps are small and they repeat, which says the cause is missing shared parts, not careless pages. So the fix is the part, and then a test that knows every page. The walk reads the two lists that are already the truth (`pages.ts` and the contract) rather than keeping a third.

Typed confirmation everywhere would follow the README's words, but every shipped spec says "confirmed" for things that can be made again. The README is corrected to the rule the specs applied, and topics move to the typed side because their subscriptions are the users' own.

## Inventory

### v1 pages

Dashboard list in `docs/design/spec.md` against `pages.ts`: Overview, Auth (users, sign in methods, email, security), Database (rows, schema, permissions, indexes, migrations, backups, SQL), Storage (files, permissions, settings), Realtime, Functions (code and deployments, runs, logs, triggers, secrets, settings, GitHub), Sites (deployments, previews, domains, environment, settings, GitHub), Email, Webhooks, AI (connect, agents, approvals, activity, setup), Logs, project Settings (General, Platforms, API keys, Signing keys, Members, Delete) and the instance pages (Projects, Members, Audit log, Setup check, Instance settings) all exist. No entry is a stub. **Missing: the `orvano.json` export.**

### Viewers

- No note: Members, General, Platforms, API keys, Signing keys, Storage settings (`storage/settings-tab.tsx`), Auth emails (`auth-email/email-templates-section.tsx`), AI agents (`ai/agents/agent-tokens-table.tsx`), Connect your AI (`ai/agents/connect-card.tsx`), Setup (`ai/setup/setup-page.tsx`).
- Told to act: `api-keys-section`, `platforms-section`, `database/landing`, `database/indexes-tab`, `agent-tokens-table`.
- Four copies of the note: `database/table-page`, `storage/bucket-page`, `functions/function-page`, `sites/parts`.

### States

- No `h1` while loading or failed: the user page, a table's rows, schema, permissions and indexes, every bucket tab, every function tab, every site tab.
- `webhooks/webhooks-page.tsx`: a failed `webhook_event_type.list` disables Add and Edit without a word, and Rotate and Delete do nothing.
- `logs/logs-page.tsx`: a failing second page of functions is asked for again and again.
- `sites/domains/target-fields.tsx`: the first 50 sites and 20 deployments only; failed deployments are silent.
- Failed reads that stay silent: `database/column-fields.tsx` (buckets), `agent-authorize/agent-consent.tsx` (projects), `ai/activity/activity-page.tsx` (agents), `functions/settings/settings-tab.tsx` and `functions/new-function-dialog.tsx` (runtimes), `functions/triggers/triggers-tab.tsx` (event types), `palette/command-palette.tsx` (projects), `database/rows/relation-picker.tsx`, `logs/filter-bar.tsx`, `database/backups/backups-page.tsx` (following a backup).
- `hint` dropped: `audit-log/audit-event-sheet`, `database/migrations/migration-sheet`, `realtime/inspector`, `storage/files/file-changes`, `link-actions`, `delete-files`, `database/rows/delete-rows`, `agent-consent`.
- A failed later page replaces the loaded rows: migrations, backups, storage landing and panel, room rules, projects, users, members.
- Bare text for an empty list: email templates, topics and recent sends, webhooks, deliveries, subscribers, room rules, function deployments.
- `webhooks/deliveries.tsx` gives no reason when the endpoint is off; the GitHub tabs' Change has no Cancel when the installations are empty or failed.

### Keyboard and announcements

- Focus not returned: `project-settings/delete-section`, `platforms-section`, `projects/projects-page` (New project), `members/members-table`, `members-page`, `pending-invitations`, `realtime/room-rule-dialog`, `storage/files/link-actions`, `email-templates-section`.
- Unmounts with focus: every Load more (40 lists), `functions/deployments/deployments-tab` (Make active, Cancel build), the GitHub tabs, `functions/invoke-tab`, `realtime/inspector-section`, `webhooks/off-banner`, `webhooks/deliveries` (Replay), the Clear filters buttons of the audit log, users, activity, rows, files and email log. `functions/logs/logs-tab` mounts again on every query.
- `ai/agents/agent-token-fields.tsx` has a `legend` inside a `div`.
- Not announced: changes to members, invitations, platforms, API and signing keys, room rules and files; a failed target read; an inspector channel error.

### Design and copy

- `border-strong`: 1.52:1 in light, 1.75:1 in dark on `surface`. `#808A9A` gives at least 3.06:1 and `#667085` at least 3.12:1 on every surface it is drawn on.
- The README says white text on `danger` and the strong colour for badge text; the console uses `on-brand` and `ink` or `brand-ink`, which are the ones that pass 4.5:1.
- Stale copy: `shell/nav.ts` (instance settings), `instance-settings/github/github-section` and `app-details` (functions only), `auth-email/email-templates-section` (before project SMTP), `ai/activity/activity-sheet` (tells admins to ask an admin).
- Several primaries: function settings, site environment, sign in methods, rows, backups.
- Own time format: `email/send-tab`; not `When`: `realtime/connections-section`, `users/user-page`.
- No Copy button: function deployment and build IDs, webhook message and event IDs, a file's owner and SHA-256.
- Numbers not aligned right: `webhooks/deliveries`, `email/topics-tab`, `email/log-tab`.
- No width cap on forms: `database/`, `storage/`.

### Checked and fine

Role checks on every control and page; confirm dialogs on every delete; the palette's catalog; the error page, the not found page and the session gate; reduced motion; page titles and the route announcer.

## Cross check

A second model read the draft against the code on 2026-12-22. Its findings changed the spec: the CI path filter for the fixture and the contract, the opener taken from the click (Safari), a walk that names its data and fails each read alone, a note for developers on admin things, axe behind one helper, the gate's exact condition, waiting out a `429`, the fixture's schema coverage, `landmark-unique` by name, announcement tests, the shared download helper and the export keyed by project. All were taken; none was refused.

## References

- Specs [0003](../0003-console-shell-design-foundation/index.md), [0074](../0074-console-on-vite/index.md), [0075](../0075-config-as-code/index.md), [0088](../0088-command-palette/index.md)
- `docs/design/design-system/README.md`, `console/AGENTS.md`
- WCAG 2.2: 1.4.11 Non text contrast, 2.4.3 Focus order, 2.5.3 Label in name, 4.1.3 Status messages
