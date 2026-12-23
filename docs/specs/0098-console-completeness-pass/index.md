# 0098. Console completeness pass

**Date**: 2026-12-22
**Status**: Accepted

## Summary

Every console page of v1 was built with its own feature, by many hands, over many weeks. This spec checks them all against one list and fixes what does not hold. One page is missing, the export of `orvano.json`, and this spec designs it: a button that downloads exactly the file `orvano pull` would write. The rest are smaller gaps that repeat: a viewer who is not told why there are no buttons, a page with no heading while it loads, a failed read nobody sees, "Load more" that loses the keyboard focus, and input borders that are too pale. Each repeating gap gets one shared part, so it is fixed once. A new browser test then walks every page, as every role, in every state, so the next page cannot bring the gaps back. The console suite also runs in Firefox and WebKit from now on.

## Requirements

**User stories**:
- As a developer, I want to export my project's setup as `orvano.json` from the console, so that I can keep it in git without installing the CLI first.
- As a viewer, I want each page to tell me that I can read and who can change things, so that I do not look for a button that is not there.
- As anyone, I want a failed or slow read to say so, with a way to try again, so that an empty page always means there is nothing.
- As a keyboard or screen reader user, I want focus to stay where I work after every dialog, page of rows and state change, so that I never start again from the top.
- As the maintainer, I want one test that knows every page, so that a new page cannot ship without its states.

**Acceptance criteria**:
- **AC-1**: Every page in the v1 list of `docs/design/spec.md` (Dashboard) has a route in `console/src/router/pages.ts` and none is a stub. `rationale.md` *Inventory* maps each to its page.
- **AC-2**: Project Settings has a page "Export" at `/project/settings/export/`, in the Settings panel after Members, for every role. Its one primary button, "Export orvano.json", reads the project (*Reads*) and downloads a file named `orvano.json`.
- **AC-3**: The file is byte for byte what `orvano pull` writes for the same project and credential level. The TypeScript builder and the C# `ConfigExport` pass the same fixture in `tools/fixtures/config/export/`, including a non BMP character, a no break space, control characters and a key made of digits, and a C# test proves the fixture uses every property of `orvano.schema.json` an export can write.
- **AC-4**: The file never holds a secret value: a configured provider's secret (Apple's too) and a webhook URL with user info or a query are environment references, with the same names `orvano pull` gives them.
- **AC-5**: If any read fails, nothing downloads and the page shows the error with its hint and Try again. The page never offers a partial file.
- **AC-6**: After a download the page lists every environment variable to set, says that function code is not in the file (when there are functions), that migrations come from `orvano db pull`, and that a webhook URL's path is written as it is (when a webhook is written as text). The result is announced.
- **AC-7**: The command palette has "Export orvano.json" for every role in a project; it opens the page and runs the export.
- **AC-8**: On every page that has a change the signed in role may not make, the person sees one shared read only note that says who can (*Read only notes*), or, on a page only admins may read, the empty state that says so. No page shows a viewer an enabled control the server would refuse, sends a request the server would refuse, or tells a viewer to do something only others can.
- **AC-9**: Every page has exactly one `h1`, in every state: loading, failed, not found and loaded.
- **AC-10**: Every read that a page or dialog needs shows when it is loading and, when it fails, its problem, its hint and Try again. No failed read looks like an empty list, disables a control without a reason, or loops. When a later page of a list fails, the rows already loaded stay.
- **AC-11**: Every "Load more" is one shared component: it says "Loading more…", keeps focus while it loads, shows a failure beside itself, and moves focus to the note that replaces it when the last page arrives.
- **AC-12**: Focus returns to the control that opened a dialog, or to a named place (*Focus rules*) when that control is gone. No control unmounts while it holds focus without handing it on.
- **AC-13**: Every completed change is announced through a status region, and each change of G-16 has a test for it.
- **AC-14**: `border-strong` reaches 3:1 against `bg`, `surface`, `surface-subtle` and `brand-subtle` in light and dark. Every page and dialog passes axe with the WCAG 2.2 A and AA tags in both themes, with landmark names unique (axe's `landmark-unique`, turned on by name because it is outside those tags) and no label that differs from its visible text.
- **AC-15**: The design system rules hold on every page: one primary button per view, shared empty and error states, `When` for times, numbers aligned right, a Copy button on every ID a person may need elsewhere. Copy is true (*Copy fixes*).
- **AC-16**: `completeness.spec.ts` walks every entry of `pages.ts` (*Page walk*). A page added to `pages.ts` without an entry in the walk fails the type check, and a page that shows an error or misses its data fails the walk.
- **AC-17**: The Playwright suite runs on Chromium, Firefox and WebKit in CI. The required check keeps its name, "Console Playwright and axe tests", and fails unless every browser passed. A change to `tools/fixtures/config/` or `contract/` runs it too.
- **AC-18**: The main flows with no test yet (*Tests to add*) have one.
- **AC-19**: `/docs/cli/config-as-code/` describes the export and compares it with `orvano pull`.

**Out of scope**, by the owner's decision: the Auth gaps (Add user, an unverified badge and filter, password resets and magic links from a user's page, bulk delete and the like) wait until after the public release; the Deferred list of `docs/scope/console.md` stays deferred. Saving stays enabled on an unchanged form (spec 0074).

## Decision

**Chosen approach**: fix in place, with shared parts for the gaps that repeat, held by one page walk test. The export is a TypeScript port of `ConfigExport.Build` that runs in the browser over `@orvano/management`, as spec 0075 settled.

**Implementation skills**: `shadcn`, `tanstack-query`, `playwright-best-practices`, and `console/AGENTS.md`.

Decisions made here:
1. **The export gets its own Settings page**, not a card on General: the panel lists it, the palette opens it, and its result (variables, notes) needs room.
2. **Every role may export.** Every read it makes is a viewer's read, and a viewer's `orvano pull` already works.
3. **The escaping table is a fixture.** .NET's `UnsafeRelaxedJsonEscaping` escapes about ten thousand code points that `JSON.stringify` does not. `tools/fixtures/config/export/escapes.json` lists the ranges; a C# test checks it against the real encoder, a console test checks the TypeScript table against it.
4. **Typed confirmation is for a delete that loses data or stops something live.** Deleting an email topic joins the typed ones (the person types its key), because its subscriptions cannot be made again by the team (an opt out is the user's alone, spec 0054). A webhook, template, room rule, domain, key or trigger can be made again and keeps a plain confirmation that says what stops. The design system README says this rule.
5. **Three browsers run the whole suite**, each split in two shards, behind a gate job that keeps the required name.

## Feature design

### Export page

`console/src/project-settings/export/`: `config-export.ts` (pure: answers to document), `config-json.ts` (the serializer and the escape table), `read-config.ts` (the reads), `export-section.tsx` (the page).

States: idle (what the file holds, the button, the CLI's `orvano pull` as the other way); exporting (the button is `aria-disabled` and says "Exporting…"; a second click does nothing); failed (AC-5); done (AC-6, with "Export again"). The section is keyed by project, so leaving the page or changing the project in the address aborts the reads and drops the result; nothing is stored. The download goes through one helper, `lib/download.ts`, taken from the function answer's download: UTF-8 with no byte order mark, the `blob:` URL revoked after one second (at once cancels the download in some browsers).

**Reads** (each paged list walked to its last page with `limit=100`, at most 4 requests at once, through `management` with the project and an abort signal, never from the query cache; a `429` whose `Retry-After` is 30 seconds or less is waited out and tried again, up to 3 times a request, as the CLI does):

| Part | Operation |
|---|---|
| `auth.sign_in_methods` | `sign_in_methods.get` |
| `auth.security` | `security_settings.get` |
| `auth.oauth_providers` | `oauth_provider.list` |
| `platforms` | `platform.list` |
| `storage.buckets` | `bucket.list` |
| `databases` | `project_database.list` |
| `database` | always `{"migrations": "orvano/migrations"}` |
| `realtime.rooms` | `room_rule.list` |
| `email.topics` | `email_topic.list` |
| `email.templates` | `email_template.list`, then `email_template.get` for each |
| `functions` | `function.list`, then `function_trigger.list` for each (it has no pages) |
| `secrets` | `secret.list` (names) |
| `webhooks` | `webhook.list` |

A template or function deleted between its list and its own read answers `404`; that fails the export like any other failure, and Try again reads all parts again. `orvano pull` does the same.

**Byte rules** (the parts JavaScript gets wrong on its own):
- The document is built from ordered entries (`Map`), never plain objects, because a JavaScript object moves keys that look like integers to the front.
- Two space indent, `\n`, `[]` and `{}` when empty, one trailing newline.
- Strings: `\"`, `\\`, `\b`, `\t`, `\n`, `\f`, `\r`; every code unit in the escape table, and every surrogate, as `\u` and four uppercase hex digits; everything else as it is (`/`, `<`, `>`, `&`, `'`, `+` and letters with accents included).
- Sorting is by UTF-16 code unit, which is both the JavaScript default and .NET's ordinal order.
- `Pick` copies a field when it is present, `null` included.
- A webhook URL needs an environment reference when, before any `#`, it holds a `?` or its authority holds an `@`.

### Value sourcing

| Value | Source |
|---|---|
| Every field of the file | The reads above, shaped as `ConfigExport` shapes them |
| `$schema` | `ConfigSchema.Id`, a constant in the port, pinned by the fixture |
| Variable names | `APPLE_PRIVATE_KEY`, `GOOGLE_CLIENT_SECRET`, then `WEBHOOK_URL_<n>` counted in sorted URL order: the order they appear in the file |
| Function note, webhook path note | The document itself: any `functions` entry; any webhook whose `url` is text |
| Who can change a page's things | *Read only notes*, checked against `x-orvano-role` |
| End note after Load more | Shown by `LoadMore` when the last page arrives from its own click |

### Shared parts

- **`ReadOnlyNote`** (`components/read-only-note.tsx`): `role="note"` and a text. It replaces the four copies, whose words stay. It renders only once the role is known.
- **`LoadMore`** (`components/load-more.tsx`): takes the infinite query. While loading it is `aria-disabled` with "Loading more…"; a failure shows its text and hint in an alert beside the button, and the button tries again; when the last page came from its own click, it gives way to the focused note "Nothing more to load." The button takes focus itself when clicked, because Safari does not focus a clicked button. Lists use `loadFailed(query)` (`components/states/load-failed.ts`) for the whole list's error: nothing was read yet, or a refresh failed over an empty list. Rows that loaded stay.
- **Page frames** (`table-page`, `bucket-page`, `function-page`, the site page, `user-page`): the header with the `h1` renders in every state. The name comes from the address; a page addressed by ID shows its kind ("User") until it loads.
- **`Table`** no longer names its scroll region after the section around it; `TableScroll` becomes `role="group"`: still named and focusable, so a keyboard can scroll it, but no landmark.
- **`FocusKeeper`** and **`useFocusReturn`** (`components/focus-keeper.tsx`): one place that keeps focus on the page, instead of a hook in every opener. The first remembers the control that had focus or was clicked (Safari does not focus a clicked button; a menu item counts as its menu's trigger) and what surrounds it. It also focuses a clicked control Safari left without focus, so code that asks what has focus gets the same answer in every browser. `Dialog` and `Sheet` use the second on their own, so every dialog follows the focus rules with no code of its own. A caller that calls `preventDefault` in `onCloseAutoFocus` places focus itself.
- **`announce(text)`** (`palette/store.ts`): the palette's status region is mounted on every console page, so every completed change speaks through it, also when its own section is gone.

### Focus rules

1. A dialog gives focus back to its opener. If the opener is gone (the row was deleted) or off, focus goes to the heading of the nearest section still on the page, else to the page's `h1`. A page may name a better place itself, such as the section's create button.
2. A button that leaves with focus on it (Make active, Change and Cancel, Clear filters) hands focus to what replaces it when the page names that, else to the nearest heading, the same way.
3. A control that is off only while an answer is on its way gets its focus back when it is on again. Focus that something else took on purpose in the meantime stays where it is.

### Read only notes

Pages that have a note keep its words. These pages get one:

| Page | Shown to | Text |
|---|---|---|
| Members | viewer, developer | "You can see who has access. Admins invite people, change roles and remove members." |
| Settings, General | viewer | "You have read access. Developers and admins rename the project, and only admins delete it." |
| Settings, Platforms | viewer | "You have read access. Developers and admins add, change and remove platforms." |
| Settings, API keys | viewer | "You have read access. Developers and admins create, roll and revoke API keys." |
| Settings, Signing keys | viewer | "You have read access. Developers and admins rotate and revoke signing keys." |
| Storage settings | viewer | "You have read access. Developers and admins change and delete buckets." |
| Auth, Email | viewer | "You have read access. Developers and admins change the emails and send tests." |
| AI, Agents | viewer | "You have read access. Developers and admins connect agents, issue tokens and revoke them." |
| AI, Setup | viewer | "Setting up an agent needs the developer role. Ask an admin if you need it." |

Connect your AI is a card on Agents: a viewer does not see its steps, only the note. On Setup a viewer sees the note and the description of what an agent can do, no commands. Instance settings, Setup check and Audit log keep their "Only admins can…" state for others; the GitHub tabs keep their line for a developer when only an admin can create the App.

### Gaps and their fixes

The full inventory with evidence is in `rationale.md`. "All" means every place the inventory names.

| ID | Gap | Fix | AC |
|---|---|---|---|
| G-1 | No `orvano.json` export | The Export page | AC-2 to AC-7 |
| G-2 | No read only note on Members, General, Platforms, API keys, Signing keys, Storage settings, Auth emails, AI agents, Connect your AI, Setup | `ReadOnlyNote` | AC-8 |
| G-3 | Connect your AI and Setup lead a viewer to steps that end in a refusal | A viewer sees the note and what the page is for, no steps | AC-8 |
| G-4 | Empty states tell a viewer to act (API keys, Platforms, Database, Indexes, agent tokens) | The viewer's sentence has no action | AC-8 |
| G-5 | No `h1` while loading or failed on 15 pages | Page frames | AC-9 |
| G-6 | Webhooks: a failed event type read disables Add and Edit silently, Rotate and Delete do nothing | The dialogs open and show the read's state inside; Rotate and Delete never wait for it | AC-10 |
| G-7 | Logs: a failing second page of functions loops | Stop on error; the filter says the list is partial, with Try again | AC-10 |
| G-8 | Domain target: only 50 sites and 20 deployments, a failure is silent | Walk all sites; deployments through `LoadMore`; errors shown and announced | AC-10 |
| G-9 | Silent failed reads: bucket choice of a file column, agent consent's projects, AI activity's agents, runtimes (two places), trigger event types, palette projects, relation picker, the Logs filter, following a backup | `LoadError` or a field error with Try again | AC-10 |
| G-10 | The `hint` is dropped (audit sheet, migration sheet, inspector, file changes, link actions, row and file deletes, agent consent) | Show `detail` and `hint` through the shared problem text | AC-10 |
| G-11 | A failed later page replaces the rows | `loadFailed` and `LoadMore` | AC-10, AC-11 |
| G-12 | Load more loses focus and never says it is loading, in all 40 lists | `LoadMore` | AC-11 |
| G-13 | Focus lost when a dialog closes (delete project, platforms, new project, members, invitations, room rules, signed links, email templates) | `useFocusReturn`; room rules and files also lost their own wrong way back | AC-12 |
| G-14 | Buttons that unmount with focus (Make active, Cancel build, GitHub Change and Cancel, Invoke, inspector controls, webhook off banner, Replay, every Clear) | `FocusKeeper` (focus rules 2 and 3) | AC-12 |
| G-15 | The function logs tab mounts again on every query change | No `key` from the query | AC-12 |
| G-16 | Changes not announced (members, invitations, platforms, API and signing keys, room rules, file edit and delete) | `announce` | AC-13 |
| G-17 | `border-strong` is 1.52:1 in light and 1.75:1 in dark | `#808A9A` light, `#667085` dark | AC-14 |
| G-18 | Landmark and label names (tables inside named sections; "Change" on a secret; a preview link) | `Table`, and labels that start with their visible text | AC-14 |
| G-19 | Several primary buttons in one view (function settings, site environment, sign in methods, rows, backups) | One primary stays: Save of the first form (function settings), Save (site environment, over Add), Save of the methods (sign in methods, over each provider's Save), Insert row in the toolbar (rows, over the empty state's), Back up now (backups, over Save settings). The others are secondary | AC-15 |
| G-20 | Bare text for an empty list, times without `When`, numbers aligned left, IDs without Copy, a form without a width cap | The shared parts | AC-15 |
| G-21 | Webhook deliveries do not say why nothing is sent when the endpoint is off; GitHub's Change has no way back when installations fail | A reason line; Cancel always shown | AC-10, AC-12 |
| G-22 | Only Chromium runs | *Browsers in CI* | AC-17 |
| G-23 | Deleting a topic is one click after a dialog | Typed confirmation | AC-15 |

### Copy fixes

- Instance settings: "Email, GitHub, updates and backups for this instance."
- The GitHub section and the App's details say "functions and sites" where they say functions.
- Auth, Email: "Sent through the project's SMTP settings, or the instance's when the project has none."
- The activity sheet without a diff: "This change has no recorded diff." for developers and admins; a viewer also reads "Only developers and admins see what changed."
- Recent decisions show the agent's name with the "via MCP" tag (design system principle 6).
- The scheduled send uses the shared time format.

### Page walk

`console/tests/walk.ts` lists every `PageKey` as:

- `url`: the address that shows the page with data;
- `shows`: a text from the mocked data that must be visible;
- `note`: per role, the read only note's text, the "Only admins can…" title, or nothing;
- `keeps`: names of buttons and fields a viewer may still use (filters, Copy, Export);
- `redirects`: the page a role is sent to instead (`settingsAgentTokens`, and `settingsDelete` below admin);
- `reads: false`: a page with no read of its own (sign in, setup, `kit`, Export, not found), which skips steps 3 to 5;
- `missing`: for a page addressed by a name or ID, the address of one that does not exist.

`completeness.spec.ts` runs, for each page:
1. as admin, developer and viewer with data: exactly one `h1`, the `shows` text, no alert, no page error, no request that fell through to the mock's `404 route.not_found`, and no request whose operation needs a higher role (`x-orvano-role` in `contract/openapi.json`);
2. as each role with a note: the note; as viewer, every enabled button, link button and form control inside `main` is in `keeps` or in the shared list (Load more, Copy, Try again, tabs, sort);
3. with every read of the page failing (the session, setup, role and project reads stay healthy): one `h1`, an alert with the problem's detail and hint, and Try again;
4. with each read of the page failing alone, one at a time: the failure's detail is on the page, or the read is in the entry's `quiet` list with a reason (a badge count, a read behind a closed dialog);
5. with every read held: one `h1` and a loading state (`role="status"` whose text starts with "Loading");
6. the `missing` address: one `h1` and the not found state;
7. axe in light and dark with data, and in light when failed.

Steps 1, 3 and 5 run on every browser; the others run on Chromium only, because they check the console's logic, not the browser's.

### Browsers in CI

`playwright.config.ts` has the projects `chromium`, `firefox` and `webkit`. `pnpm test:e2e` runs Chromium; `pnpm test:e2e:all` runs the three. In CI, `console-e2e-build` builds the console once and hands `console/out` over as an artifact; the matrix `console-e2e-browsers` runs each browser in two shards (reports named `playwright-report-<browser>-<shard>`); `console-e2e`, named "Console Playwright and axe tests", gathers them with the condition the .NET gate has (`always()` and the change needs the job) and passes only when both results are `success`, so a cancelled or skipped part fails it. `ci-changes.sh` turns `console_e2e` on for `tools/fixtures/config/*` and `contract/*` too.

axe runs on Chromium only: injecting it crashes Playwright's Firefox build, and its rules read the DOM and computed styles, which do not differ enough to find more. Every spec imports its `AxeBuilder` from `tests/axe.ts`, which scans on Chromium and finds nothing elsewhere, so the rest of each test still runs. Every test page gets a clipboard of its own from `tests/fixtures.ts`, because only Chromium can grant the real one and tests that run side by side would share it. `tabKey()` in `tests/helpers.ts` is the key that moves to the next control: Safari on a Mac skips links and buttons on a plain Tab. Focus tests open dialogs with the keyboard and, once for each shared part, with a click. A test that cannot run in one browser carries `test.skip` with the reason. The triage of the first WebKit run is part of build step 7.

### Security model

The export reads as the signed in member and adds no endpoint, credential or outbound request. The file is made in the page and downloaded from a `blob:` URL that is revoked a second later. It holds no secret (AC-4); the page warns about tokens in a webhook URL's path. Nothing is stored in the browser. The page walk proves that no role's page sends a request above its role; the server stays the only enforcement.

### Critical test scenarios

- The port writes `expected.json` for `answers.json`, byte for byte, and the C# builder writes the same (AC-3).
- The TypeScript escape table equals `escapes.json`, and `escapes.json` equals the encoder for every UTF-16 code unit (AC-3).
- A webhook URL with a query, a Google secret and an Apple key appear only as references (AC-4).
- The second page of buckets fails: no download, the problem and Try again; Try again downloads (AC-5).
- 101 buckets give a file with 101 buckets; a `429` with `Retry-After` is waited out (AC-2).
- The downloaded bytes equal the built text on each browser; changing the project drops the result (AC-3, AC-6).
- `border-strong` against its four surfaces, computed from the tokens in both themes (AC-14).
- One announcement test for each row of G-16 and for the export (AC-13).
- A viewer exports; the palette exports (AC-2, AC-7).
- The page walk (AC-1, AC-8, AC-9, AC-10, AC-14, AC-16).
- Load more: focus while loading, after a failure, after the last page (AC-11).
- One focus test for each row of G-13 and G-14 (AC-12).
- The unsubscribe page when the server cannot answer: it never says the link is dead, and Try again reads it (AC-10).
- Webhooks with event types failing: Rotate and Delete work, Add shows the failure (AC-10).

### Tests to add

Functions: delete a deployment, edit and delete a trigger, change and delete a secret, save runtime and invoke rules, set, change and remove the GitHub link. Sites: the GitHub link. Viewer: functions list, deployments, triggers, secrets, runs and GitHub; site settings and GitHub; storage and database landing; overview; AI connect and setup. axe: the site GitHub tab, New bucket, New table, Add index and Rename dialogs, Settings Members, not found.

## Build plan

Tracer Bullet: the export end to end first, then the shared parts, then each area on them, then the test that holds it all.

1. The thread: the port, the serializer, the reads, the page, the panel entry and the palette action, with both sides of the fixture and the page's tests (AC-2 to AC-7).
2. The docs for the export (AC-19).
3. Shared parts: `ReadOnlyNote`, `LoadMore`, `FocusKeeper`, page frames, `Table` names, the `border-strong` token (with its usage text) and the README rules (AC-8, AC-9, AC-11, AC-12, AC-14).
4. Project areas: Auth, Database, Storage, Realtime, Functions, Sites (AC-8, AC-10 to AC-13, AC-15).
5. The rest: Email, Webhooks, AI, Logs, Settings, Members, instance pages, palette (AC-8, AC-10 to AC-13, AC-15).
6. The page walk and the missing flow tests (AC-1, AC-16, AC-18).
7. Firefox and WebKit with the triage of their failures, the CI jobs and `ci-changes.sh` (AC-17).

No database change and no contract change.

## Consequences

**Good**: the console's rules are checked by a test that reads the page list and the contract, not by memory. Repeating gaps are fixed in one place each. A project's setup can leave the console without the CLI.

**Costs**: the export's shape now lives in two languages; the shared fixture is what keeps them equal, so a new `orvano.json` field needs both. CI runs six console jobs instead of one. Darker control borders change the look of every form and secondary button, and of the docs site, which shares the token.

**Risks**: a .NET upgrade may change the encoder's Unicode table; the C# test fails then and names the file to regenerate.

## Follow-up

- `website/playwright.config.ts` still runs Chromium only (feature 90's area).
- Splitting the console's 950 kB main chunk.
- The Auth gaps listed under *Out of scope*, after the public release.

## Rationale

See [rationale.md](rationale.md): the options, and the inventory this spec comes from.
