# 0088. Command palette: ⌘K opens every page, the project's named resources and every page level action the signed in role may use, through the dialogs the pages already own

**Date**: 2026-12-14
**Status**: Accepted

## Summary

Pressing ⌘K (Ctrl+K off macOS), or the **Search or run…** button in the top bar, opens one search box over the console. It lists every page you may see, the project's tables, buckets, functions, email templates and webhooks by name, every project to switch to, and every action your role may use: in place ones (theme, sidebar, change password, sign out, copy the project ID, new project) and page ones (New table, Add column, Invite member, Create API key, Delete bucket and the rest).

A page action never runs inside the palette. The palette moves to the page that owns it and hands that page a one time request (an "intent", kept in memory, never in the address), and the page runs the very function its own button runs, opening its own dialog with its own form, checks, role gate and confirm. Destructive actions are listed, marked, and only ever open the page's own confirm. The last five pages and resources you opened are kept per account in this browser and cleared when you sign out. The server is unchanged: it still checks every call.

## Requirements

**User stories**:

- As a developer, I want to press ⌘K and type "new tab" to create a table, so that I never hunt through the sidebar and tabs for a button.
- As anyone signed in, I want to type a page or resource name ("logs", "posts", "avatars") and land there, so that the keyboard is enough to move around the console.
- As a viewer, I want the palette to offer only what I may do, so that I never pick an action that a page then refuses.
- As an admin, I want deletes reachable from the palette but always behind the same typed confirm, so that speed never skips a safety check.

**Acceptance criteria** (the contract):

Opening and closing

- **AC-1** (the shortcut): on every page drawn in the console frame (`frame: "console"`, the not found page and the kit included), ⌘K on macOS and Ctrl+K elsewhere (`isMac()`; on macOS Ctrl+K stays the text fields' "cut to the end of the line"; no Shift or Alt) toggles the palette from anywhere on the page, a text field or the SQL editor (a `Textarea`) included. The handler listens on `window` in the capture phase and prevents the browser default (Firefox's search bar). It is ignored while focus is inside another open Radix dialog: any `[role="dialog"]` or `[role="alertdialog"]` that is not the palette (dialogs, alert dialogs, the navigation and panel sheets, and popovers such as the project switcher, which Radix also marks `dialog`), so a focus trap is never broken; an open dropdown menu does not block it (the menu closes as focus leaves). Inside the palette it closes it. The listener is not gated by the sidebar (the not found page has none). Entry pages (sign in, setup, invite, device, authorize, the password and unsubscribe pages) have no palette and no handler.
- **AC-2** (the trigger): the top bar's right group reads, in order: Local dev badge, approvals badge (project pages), the palette trigger, theme, account (design system README order). The trigger is a 32px `variant="outline"` button: from 1024px wide it is 220px with a search icon, the text "Search or run…" in `text-ink-muted` and a `kbd` hint from `shortcutLabel("K")` ("⌘K", or "Ctrl+K", the format ⌘B's tooltip already uses); below 1024px it is a 32px icon button with the same tooltip. Either way its accessible name is "Search or run a command", it carries `aria-keyshortcuts` from `ariaShortcut("K")` (`Meta+K` on macOS, `Control+K` elsewhere) and `aria-haspopup="dialog"`, and it opens the palette. `shortcutLabel` and the platform test move from `top-bar.tsx` to `src/lib/keys.ts`, shared by both shortcuts.
- **AC-3** (the dialog): the palette is a Radix `Dialog` holding a cmdk `Command`, mounted once in `ConsoleShell` (`src/palette/command-palette.tsx`), with `data-palette` on its content (the ⌘K handler's mark) and `vimBindings={false}` on the `Command` (cmdk otherwise reads Ctrl+K in its input as "move up", so a second Ctrl+K could not close it). `src/components/ui/command.tsx` gains the group heading style the palette needs (`text-caption text-ink-muted`) and a `CommandShortcut`. Drawn per the design system: `surface`, `radius-lg`, `shadow-popover`, on the `bg-overlay` scrim, 640px wide (`DialogContent size="lg"`, no close button, no padding) at 15vh from the top from 640px wide, full width at the top below 640px; the list scrolls inside at most 60vh. It has a visually hidden title "Command palette" and description "Search pages, resources and actions. Use the arrow keys to move, Enter to choose and Escape to close." The input (`aria-label` "Search or run a command", placeholder "Search or run…") takes focus on open with an empty query. Escape (in the first step), a click on the scrim and ⌘K close it; a close with no choice returns focus to what had it before (Radix's default; the trigger when it opened it). Each open starts at the first step with an empty query.

What it lists

- **AC-4** (pages): one **Go to** item per page in `pages.ts` with `frame: "console"`, except `kit`, `settingsAgentTokens` (a redirect) and pages that need a selected thing (`authUser` `?id=`, `emailTemplate` `?key=`, the table, bucket and function tabs). Built by walking `pages` (`src/palette/pages.ts`):
  - its text is the page title; the item's cmdk `value` is the page key (unique), and its `keywords` are the title, the area's rail label (`serviceNav[area].label`) and, when the page's path is in one of `nav.ts`'s exported lists (`instanceNav`, `authNavItems`, the values of `databaseNav`, `storageTabs`, `emailTabs`, `functionTabs`, `functionSecretsPage`, `aiTabs`, `settingsNavItems`), that entry's label (so "Database schema" finds "Table schema");
  - its icon is the instance page's own icon (`instanceNav`) or the area's rail icon (`serviceNav[area].icon`), and its group detail reads the area label ("Settings · API keys" reads "API keys" with the detail "Settings");
  - its minimum role is the `minRole` of the matching `instanceNav` or `settingsNav` entry (Audit log, Instance settings and Delete project: admin), else viewer;
  - it is a stub when `pages.ts` or its `nav.ts` entry says `stub` (either wins), and a stub is listed only where `isListed()` allows (the dev server).
  Instance pages are listed everywhere; project pages only inside a project (a valid `?project=`) and open in it (`projectHref`). The current page is listed and its accessible name ends ", current page". Pages are hidden, never disabled, below their minimum role.
- **AC-5** (pages that need a target): the table tabs (Schema, Permissions, Indexes), the bucket tabs (Rules, Settings) and the function tabs (Runs, Logs, Triggers, Invoke, GitHub, Settings) are reached through their resource: each resource item has a second item beside it, "Open posts in…" (`value` `open:<kind>:<key>`), whose second step lists that kind's tabs from `nav.ts` ("posts › Schema"). Choosing a resource itself opens its landing tab.
- **AC-6** (named resources): inside a project, the palette reads, while it is open, the project's tables (`useSchema(project, enabled)`, the Database area's one query and key), email templates (`useAllEmailTemplatesQuery(project, enabled)`, the Send tab's key), and buckets, functions and webhooks through their `listAll` at 50 a page under the palette's own keys `["palette", project, "bucket" | "function" | "webhook"]` (`staleTime` 30 seconds, `retry: false`), stopping after 200 items: a 201st item read means the list was cut (one more page is fetched to know). Both existing hooks gain an optional `enabled` argument (default true). No query uses `keepPreviousData`; every key holds the project, so a switch shows the new project's lists or their loading state. Resources show only once the query has text (their groups are not mounted on an empty query), in one group per kind ("Tables", "Buckets", "Functions", "Email templates", "Webhooks"). Each item reads the resource's name (a webhook's URL without its scheme, a template's name then its key in monospace) and opens its landing: a table's Rows (`/project/database/?table=<name>`), a bucket's Files (`/project/storage/?bucket=<name>`), a function's Deployments (`/project/functions/?function=<name>`), a template's editor (`/project/email/template/?key=<key>`), a webhook's deliveries (`/project/webhooks/?webhook=<whk_ID>`). A cut list adds a last line to its group: "Showing the first 200 buckets. Open Storage for all." (a Go to item). A kind whose read fails shows one item "Could not load buckets. Try again" that refetches; one still loading shows `Loading buckets…` (`CommandLoading`).
- **AC-7** (projects): every project from `useAllProjects(open)`, shown once the query has text, in a "Projects" group. Choosing one opens `switchHref(page.area, id)`, a new function in `src/shell/project-id.ts`: the rail route of the current page's area (`serviceNav[area].route`, so a Settings page lands on General and a Database page on the Database landing) in that project, with no other parameter; on an instance page (no area) the project's Overview. The project switcher uses it too, in place of its inline `projectHref(area.route, …)` (its own `database` fallback stays only for a page with no area, which the switcher never shows). The current project's accessible name ends ", current project".
- **AC-8** (actions, the catalog): every action in the table below is an item in an **Actions** group, with its icon, its text and, for ⌘B, a `kbd` from `shortcutLabel("B")`. An action is listed only when the caller's role meets its minimum role (`hasRole(useRole(), minRole)`), its scope applies (project actions only inside a project; "Toggle sidebar" only where the page has a sidebar), and, for a target action, its kind's list is loading or holds at least one item. A hidden action is absent, never disabled. The catalog lives once, as data, in `src/palette/actions.ts` (`paletteActions`, keyed by `PaletteActionId`); each item's cmdk `value` is its ID and its `keywords` its text plus the catalog's words.
- **AC-9** (the empty query): with no text the list shows, in order: **Recent** (AC-15, at most 5), **Go to** (the current area's pages first, then the rest in `pages.ts` order), **Actions** (the current area's first, then the rest in catalog order). With text, cmdk's built in matching ranks every item by its `value` and `keywords`, and groups keep the order Recent, Go to, the resource kinds, Projects, Actions; a group with no match is hidden.
- **AC-10** (no results and counts): with text and no match the list shows "No results for “<query>”." and "Try a page, a table name or an action such as New table." A polite live region inside the dialog, apart from the input (whose combobox announces only the active item), says the number of matching items ("12 results", "1 result", "No results") 300ms after the query stops changing; it says nothing on open or on an empty query.

Running

- **AC-11** (moves): choosing a page, resource or project closes the palette, and the move runs from the palette's `onCloseAutoFocus` (with `preventDefault`), so the palette has unmounted before the page changes and Radix never returns focus to the trigger. The usual page effects follow (title, route announcer, focus on `main#main h1`). Choosing the current page with no other change only closes, and focus returns as on any close. A move that keeps the page key (path and `?project=`, so the page effects neither announce nor move focus: another table on the Rows tab) is finished by the palette itself: it focuses `main#main h1` once it has rendered (the page effects' `focusHeading`, now exported) and its announcer says the new page's title. Unsaved changes are guarded for every move: `LeaveGuard` (`src/email/leave-guard.tsx`, the email template editor) moves from its document click capture to React Router's `useBlocker`, blocking while `dirty` any move whose path differs; its "Discard unsaved changes?" dialog then calls `blocker.proceed()` on Discard and `blocker.reset()` on Cancel, with focus back on what had it (the opener of the move, or the page `h1`). This covers palette moves, the project switcher (which today skips the guard) and Back, through one path; `beforeunload` stays for reloads and closed tabs. `useBlocker` is exported only from `src/router/navigation.tsx` (the one adapter). Items are at least 44px tall on a coarse pointer (`pointer-coarse:min-h-11`). Holding ⌘ or Ctrl while choosing a page or resource (the Enter key or a click: the palette tracks the modifiers of the last `keydown` in the capture phase and of the last `pointerdown` on an item, since cmdk's `onSelect` carries no event) opens it in a new tab (`window.open` of the `/console` address, `noopener`) and keeps the palette open.
- **AC-12** (in place actions): "Use system theme", "Use light theme", "Use dark theme" call `useTheme().setTheme` (the current one's accessible name ends ", current"); "Toggle sidebar" calls the shell's `toggle` (as ⌘B does); "Copy project ID" writes the `prj_` ID to the clipboard and the palette's announcer says "Project ID copied" (or "Could not copy. The project ID is <id>." when the clipboard refuses). "Change password", "Sign out" and "Sign out everywhere…" are intents consumed by `AccountMenu` (always mounted on console pages) through `usePaletteAction`, running the same `setDialog("password")`, `run(false)` and `setDialog("everywhere")` its menu items run, so their focus returns, failures and busy state are the menu's own (a failed sign out shows the "everywhere" dialog with the failure, as today; focus returns to the account button). "New project" opens a `NewProjectDialog` the palette renders itself, with the palette trigger as its `opener`; the Projects page and the switcher keep their own. Every in place action runs after the palette has closed (AC-11's `onCloseAutoFocus`).
- **AC-13** (page actions through an intent): choosing a page action closes the palette; after it has unmounted, the palette records the intent `{ action, project, target, href, at, arrived }` in `src/palette/intent.ts` and moves with `useRouter().push(href)` (or does not move when the address already shows `href`). `href` is the action's page in the address's project with its target's parameter where the catalog says so ("Target passed by" below).
  - **Arrival and dropping**: the palette follows every committed location (`usePathname()` and `useSearch()`, Back and Forward and `replace` moves included) with `followIntent`: the first location that shows `href` (the same path, and every parameter of `href` with the same value; the page may add parameters of its own) marks the intent arrived, and `at` restarts then; any later location that does not show it drops it. Before arrival, a committed location that is neither the one it was made on nor `href` drops it, and so does a minute without arriving (a leave guard's Cancel leaves the address unchanged, so its intent waits out that minute or the next move). After arrival it is dropped 10 seconds later; if it was never run (its page's data never became ready), the palette's announcer says "<action text> could not open. Try again from the page." Otherwise a drop is silent.
  - **The consumer**: the component that owns the action's dialog state calls `usePaletteAction(id, run, { enabled, ready, target })`, subscribed to the store with `useSyncExternalStore`, so it fires on a fresh mount and on a page that is already showing. It runs only when the intent is that action, it arrived under 10 seconds ago, its `project` equals the address's `?project=` (null on instance pages), its `target` is accepted (equal to `target` when the component passes one; a component that receives the target from the intent instead, as the Webhooks list does, passes `target: "any"` and reads it from `run`'s argument), and `ready` is true. It clears the intent synchronously before calling anything (so StrictMode's second effect finds none). If `enabled` (the component's own role gate: `canChange`, `isAdmin`, `canUpload`) is false, it drops the intent and the announcer says "You cannot <action text, lower case> here." Otherwise it calls `run`, the same function the component's button calls.
  - **Where the hook sits**: in the component that already holds the dialog's open state, which must stay mounted while the dialog is open; the catalog's "Runs in" column names it. No consumer sits under a `key` that changes when the dialog opens.
  - **Focus**: on a page change, the page effect focuses the `h1` unless the dialog opened first (its `moved()` check stops the wait); either way the dialog takes focus when it opens, and on close returns it where that page's dialog already does (its `opener` or `onCloseAutoFocus`: the button that opens it), or to the page `h1` when the component has no such button on screen (a sheet closed, a list not loaded).
- **AC-14** (target actions): an action with a target kind opens a second step: a chip with the action's text ("Add column") before the input, the placeholder "Choose a table", the input's accessible name "Add column. Choose a table", and the project's resources of that kind (AC-6, shown with no text typed). Choosing one runs AC-13 with it. Backspace in the empty input (the input's own `onKeyDown`) or Escape (the dialog's `onEscapeKeyDown` with `preventDefault`) goes back to the first step with the earlier query; Escape there closes. The steps are one `Command`, so the input keeps focus. When the address already names a resource of that kind (`?table=posts`), that one is listed first and its accessible name ends ", open now".
- **AC-15** (recents): choosing a page or resource (not an action, not a project, not a cut list's line) records it in `localStorage["orvano:palette:<account id>"]` (the session's `account.id`, an `acc_` ID), JSON `{ "v": 1, "recent": [{ "kind": "page" | "table" | "bucket" | "function" | "email_template" | "webhook", "key": "<page key, or the address value of AC-6: the name, the template key, the webhook ID>", "project": "<prj_ID>" | null, "label": "<text shown when chosen>" }] }`. An item's identity is `kind`, `key` and `project` together; choosing it again moves it to the front; newest first; at most 20 kept. **Recent** shows the first 5 whose `project` is null (an instance page) or equals the address's project (so outside a project only instance pages show); a resource item shows its current label when its kind's list has loaded, is hidden when that loaded and complete (not cut) list no longer has it, and shows its stored label otherwise (loading, failed or cut). A record that cannot be read (bad JSON, unknown `v`, a page key `pages.ts` no longer has, an unknown kind) is dropped silently; a failed write (private mode, quota) is ignored. "Sign out" and a successful "Sign out everywhere" (the account menu and the session gate's own sign out, through `signOut` in `session.ts`) remove the key of the account that signed out; a session that ends on the server (a `401`) leaves it, for the same account's next sign in. Nothing else is written to browser storage, and nothing goes to the server.

Roles and safety

- **AC-16** (roles): the palette offers exactly what the pages offer: a viewer gets every page they can open and the in place actions, and no change action; a developer gets every action whose minimum is developer; an admin gets all. A role change while the palette is open (`RoleChangeNotice` refetched the session) updates the list. The server is unchanged and checks every call; a `403` from a dialog behaves as it does today.
- **AC-17** (destructive actions): the destructive actions (marked **D** in the catalog) show a trash icon, their text with "…" ("Delete bucket…"), `text-destructive` on the icon only, and "Destructive." in their accessible description (`aria-describedby` to a visually hidden span), never colour alone. Running one only opens the page's own confirm (typed name where the page asks for one; for Drop table the migration plan and review the menu item starts, whose plan call is the page's own, as when the menu item is chosen). Nothing is deleted by the palette, and no confirm is skipped or prefilled.

Quality

- **AC-18** (accessibility, WCAG AA): the input is the cmdk combobox (`role="combobox"`, `aria-expanded`, `aria-controls` the list, `aria-activedescendant` the active item); the list is a `listbox` named "Results" (`CommandList label`) with named groups; every item has a visible text, its icon is `aria-hidden`, and a page item whose title repeats another (two "Settings") carries its area in its accessible name ("Settings, Instance"); the active item has a visible style that is not colour alone (`bg-surface-subtle` plus a 2px inset `ring` on `data-[selected=true]`); the step chip reads "Step: Add column" to a screen reader; contrast meets AA in light and dark; everything works with the keyboard alone (arrows, Home, End, Enter, Escape, Backspace); reduced motion shows no open animation.
- **AC-19** (tests): Playwright tests on the API mock (`tests/palette.spec.ts`; helpers in `tests/palette.ts` reuse `fixtures.ts`, `database.ts`, `functions.ts` and `storage.ts`) prove: ⌘K and Ctrl+K open and close it from a page, a text field and the SQL editor, do nothing inside another open dialog, sheet or popover, and are absent on the sign in page; the trigger opens it and focus returns on close; every page item of AC-4 for an admin opens its page (a loop over the exported page list, checking the title); every catalog action, for a role that meets its minimum, runs its owner's function (a loop over `paletteActions` with each action's expected dialog title or effect in `tests/palette.ts`, so a catalog entry with no consumer fails), with the resources it needs answered by the mock; a viewer sees no change action and a developer no admin action; a destructive action opens its confirm and sends no `DELETE`; a target action's second step, Backspace and Escape; resources appear only with text, from the address's project, and a project switch shows the new project's lists; an intent for another project, an expired one, one followed by a move elsewhere and one whose role gate refuses never open a dialog; the leave guard asks before a palette move and before a switcher move, Discard then runs the move and the action, and Cancel stays; recents survive a reload, stay per account, follow the project rule, and are cleared by Sign out; the results count is announced; ⌘ or Ctrl Enter opens a new tab. Axe scans with the palette open, in the target step and with no results, in light and dark, at 1440px and at 375px (the icon trigger).
- **AC-20** (docs): a new docs page `/docs/start/command-palette/` ("The command palette", sidebar after "The project overview") lists the shortcut, what the palette finds, every action with its minimum role, recents and how they are cleared. A website Playwright test reads `console/src/palette/actions.ts` and fails when an action's text is missing from the page. No code sample: the feature has no API. Spec 0074's follow up "Add ⌘B to the command palette" is ticked.

**The action catalog** (minimum role = the gate the owning component uses, checked against the code; D = destructive):

| ID | Text | Scope | Min role | Target | Target passed by | Runs in (the consumer and what `run` does) |
|---|---|---|---|---|---|---|
| `theme.system`, `theme.light`, `theme.dark` | Use system theme, Use light theme, Use dark theme | any | viewer | | | the palette (`setTheme`) |
| `sidebar.toggle` | Toggle sidebar (⌘B) | pages with a sidebar | viewer | | | the palette (the shell's `toggle`) |
| `account.change_password` | Change password | any | viewer | | | `AccountMenu`: `setDialog("password")` |
| `account.sign_out` | Sign out | any | viewer | | | `AccountMenu`: `run(false)` |
| `account.sign_out_everywhere` | Sign out everywhere… | any | viewer | | | `AccountMenu`: opens its confirm |
| `project.copy_id` | Copy project ID | project | viewer | | | the palette (clipboard) |
| `project.new` | New project | any | developer | | | the palette's own `NewProjectDialog` |
| `members.invite` | Invite member | any | admin | | | `/members/`, `MembersPage`: `setInviting(true)` |
| `database.new_table` | New table | project | developer | | | `/project/database/`, `DatabaseFrame` (always mounted in the area): its own `NewTableDialog`, `opener` the panel's New table button when on screen, else the `h1` |
| `database.add_column` | Add column | project | developer | table | `?table=` | `/project/database/schema/`, `SchemaTab`: its Add column `setOpen(true)` |
| `database.add_index` | Add index | project | developer | table | `?table=` | `/project/database/indexes/`, `IndexesTab`: `setOpen(true)` |
| `database.insert_row` | Insert row | project | developer | table | `?table=` | `/project/database/`, `RowsPage`: `openInsert()` |
| `database.rename_table` | Rename table | project | developer | table | `?table=` | `/project/database/schema/`, `TableActions`: `setRenaming(true)` (extracted from the menu item) |
| `database.drop_table` | Drop table… (D) | project | developer | table | `?table=` | `/project/database/schema/`, `TableActions`: the menu item's `flow.planFromMenu` (extracted), `origin` the Table actions button; ready when not `flow.planning` |
| `storage.new_bucket` | New bucket | project | developer | | | `/project/storage/`, `StorageFrame`: its own `NewBucketDialog`, as New table |
| `storage.upload` | Upload files | project | developer | bucket | `?bucket=` | `/project/storage/`, `FilesTab`: the hidden file input's `click()` while the person's own press still counts (`navigator.userActivation`; `showPicker()` opens nothing in WebKit, spec 0098); without that, focus the Upload button and announce "Press Enter to choose files." `enabled` is `canUpload` |
| `storage.delete_bucket` | Delete bucket… (D) | project | developer | bucket | `?bucket=` | `/project/storage/settings/`, `SettingsTab`: opens its typed confirm |
| `functions.new` | New function | project | developer | | | `/project/functions/`, `FunctionsFrame`: its own `NewFunctionDialog`, as New table |
| `functions.deploy` | Deploy function | project | developer | function | `?function=` | `/project/functions/`, `DeploymentsTab`: `setDeploying(true)` |
| `functions.add_trigger` | Add trigger | project | developer | function | `?function=` | `/project/functions/triggers/`, `TriggersTab`: its Add trigger function |
| `functions.add_secret` | Add secret | project | developer | | | `/project/functions/secrets/`, `SecretsPage`: its Add secret function |
| `functions.delete` | Delete function… (D) | project | developer | function | `?function=` | `/project/functions/settings/`, `SettingsTab`: opens its confirm |
| `email.new_template` | New email template | project | developer | | | `/project/email/templates/`, `TemplatesTab`: `setOpen(true)` |
| `email.new_topic` | New email topic | project | developer | | | `/project/email/topics/`, `TopicsTab`: its New topic function |
| `email.delete_template` | Delete email template… (D) | project | developer | email template | `?key=` | `/project/email/template/`, `TemplateEditor`: opens its delete confirm |
| `webhooks.add` | Add webhook | project | developer | | | `/project/webhooks/`, `WebhooksPage`: opens the add dialog |
| `webhooks.send_test` | Send test event | project | developer | webhook | `?webhook=` | the deliveries view, `Deliveries`: `test(button)` with its Send test event button (the button's own function, which sends one test message, as a click does); ready when the endpoint has loaded; `enabled` is `canChange` and the endpoint enabled |
| `webhooks.rotate_secret` | Rotate webhook secret | project | developer | webhook | the intent only (the list page, no `?webhook=`) | `/project/webhooks/`, `WebhooksPage` with `target: "any"`: keeps the ID, reads it with `useWebhookQuery` when the loaded pages lack it, then `setRotating(webhook)`; a `404` announces "That webhook no longer exists." |
| `webhooks.delete` | Delete webhook… (D) | project | developer | webhook | the intent only | `/project/webhooks/`, `WebhooksPage`, as rotate: `setRemoving(webhook)` |
| `realtime.add_rule` | Add room rule | project | developer | | | `/project/realtime/`, `RoomRulesSection`: opens the add dialog |
| `ai.issue_token` | Issue agent token | project | developer | | | `/project/ai/`, `AgentTokensTable`: `setCreating(true)` |
| `settings.add_platform` | Add platform | project | developer | | | `/project/settings/platforms/`, `PlatformsSection`: opens the add dialog |
| `settings.create_api_key` | Create API key | project | developer | | | `/project/settings/api-keys/`, `ApiKeysSection`: `setCreating(true)` |
| `settings.rotate_signing_key` | Rotate signing key | project | developer | | | `/project/settings/signing-keys/`, `SigningKeysSection`: `setRotating(true)` |
| `settings.rename_project` | Rename project | project | developer | | | `/project/settings/`, `GeneralSection`: focuses the name field and selects its text (no dialog) |
| `settings.delete_project` | Delete project… (D) | project | admin | | | `/project/settings/delete/`, `DeleteSection`: opens its typed confirm |

`/develop` reads each owner's gate while building; where it differs from the table, the page wins and the catalog follows it, and the difference is written into this spec's Amendments.

What is not an action here: things done to one item of a list the palette does not search (a row, a file, a user, a member, an API key, a signing key, a topic, a build, a deployment, a run, a message, an approval, a subscriber, a scheduled send, a room rule, a platform, a secret) are reached by opening their page; so are forms and switches that are a page's whole content: Send and Schedule on the Email Send tab, the Auth sign in methods and security settings, the auth email templates, project and instance SMTP, the GitHub App setup, the General rename's Save, and the Connect your AI card's copy buttons. The console AGENTS.md gains the rule that a new page level button that opens a dialog adds its catalog entry.

## Decision

**Chosen option**: Option 2: one client side catalog (pages from `pages.ts` and `nav.ts`, actions as data) in a cmdk dialog, with page actions run by an in memory, one time intent that the owning component consumes to run its own button's function.

The palette knows what exists and who may use it; each page keeps how it is done. No form, check or confirm is written twice, and no server change is made.

**Implementation skills**: `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`) · `playwright-cli` (`microsoft/playwright-cli`, `.claude/skills/playwright-cli/`)

## Feature design

### Files this feature creates or changes

| File | What |
|---|---|
| `console/src/palette/command-palette.tsx` | `CommandPalette` (the dialog, the two steps, groups, the announcer, the ⌘K handler, the location follower) |
| `console/src/palette/palette-trigger.tsx` | The top bar button; the open state lives in a tiny store (`usePaletteOpen`) the trigger, the shell and the handler share |
| `console/src/palette/pages.ts` | `palettePages()`: the Go to list from `pages.ts` and `nav.ts` (AC-4) |
| `console/src/palette/actions.ts` | `PaletteActionId`, `paletteActions` (the catalog, data only) |
| `console/src/palette/intent.ts` | The intent store, `followIntent`, `usePaletteAction` (AC-13) |
| `console/src/palette/resources.ts` | The resource queries and addresses (AC-6) |
| `console/src/palette/recents.ts` | Read, write and clear (AC-15) |
| `console/src/router/navigation.tsx`, `page-effects.tsx`, `src/email/leave-guard.tsx` | `useBlocker` exported from the adapter; `focusHeading` exported; the guard on `useBlocker` (AC-11) |
| `console/src/lib/keys.ts` | `isMac()`, `shortcutLabel()`, `ariaShortcut()`, `isModKey()`, `isTyping()`, `inDialog()`, shared by ⌘B and ⌘K |
| `console/src/shell/console-shell.tsx`, `top-bar.tsx` | Mount the palette, the trigger; ⌘B reads `keys.ts` |
| `console/src/shell/project-switcher.tsx`, `project-id.ts` | `switchHref` (AC-7) |
| `console/src/database/schema.ts`, `src/email/templates.ts` | An optional `enabled` argument (AC-6) |
| `console/src/auth/account-menu.tsx`, `session.ts` | The three account intents; `signOut` clears the account's recents |
| The owning components of the catalog | One `usePaletteAction` call each, next to their button; `TableActions` gets its two menu handlers as named functions; the three area frames render their own New dialog |
| `console/tests/palette.spec.ts`, `tests/palette.ts`, `tests/a11y.spec.ts` | AC-19 |
| `website/src/content/docs/docs/start/command-palette.mdx`, `website/sidebar.mjs`, `website/tests/docs.spec.ts` | AC-20 |
| `console/AGENTS.md` | Key files row and the catalog rule (by `/sync`) |

### Data model sketch

No server data. Two client stores:

| Store | Shape | Lifetime |
|---|---|---|
| Intent (module memory, `intent.ts`) | `{ action: PaletteActionId, project: string \| null, target: string \| null, href: string, at: number, arrived: boolean }` or null; one at a time, a newer replaces an older | Until run, dropped (AC-13) or the tab closes |
| Recents (`localStorage["orvano:palette:<acc_ID>"]`) | `{ v: 1, recent: RecentItem[] }`, at most 20, newest first, unique by `kind` + `key` + `project`; `RecentItem` = `{ kind, key, project, label }` | Until sign out of that account, or the browser clears it |

### State transitions

The palette: `closed` → (⌘K, trigger) → `open, step 1` → (target action, "Open … in…") → `open, step 2` → (Backspace on empty, Escape) → `open, step 1` → (Escape, scrim, ⌘K, a choice) → `closed`.

The intent: `none` → (chosen, after the palette closed) → `pending` → (the address shows `href`) → `arrived` → (its consumer mounted, `ready`, same project, accepted target) → cleared, then `run` or refused (`enabled` false) → `none`; `pending` → (another address, or a minute) → `dropped`; `arrived` → (10 seconds, or a later address that does not show `href`) → `dropped` → `none`.

### API surface

No new endpoint. Reads the palette makes while open, all existing `management` reads with the caller's own session (so the server's role check applies):

| Read | When | Key |
|---|---|---|
| `project.list` (all pages) | open | `useAllProjects`' key, shared with the switcher |
| `schema.get` | open, in a project | `schemaKey(project)`, shared with the Database area |
| `email_template.list` (all pages) | open, in a project | `useAllEmailTemplatesQuery`'s key, shared with the Send tab |
| `bucket.list`, `function.list`, `webhook.list` | open, in a project | `["palette", project, kind]`, at most 200 items plus one to detect a cut |

### Value sourcing

| Action | Value produced or displayed | Source |
|---|---|---|
| Show pages | text, keywords, icon, detail, path, min role, stub | `pages.ts` `title`, `path`, `area`, `stub`; `nav.ts` labels and icons from `instanceNav`, `serviceNav` and the exported tab lists, `minRole` from `instanceNav` and `settingsNav`, `isListed()` |
| Show actions | text, keywords, icon, scope, min role, target kind, page, destructive | `paletteActions` in `actions.ts` (min role mirrors the owner's gate); icons in `command-palette.tsx` by ID |
| Decide what the caller may see | role | `useRole()` (the session's `role`) |
| Decide project scope | current project | `useProjectId()` (`?project=`) |
| Decide the current area | area | `usePage().area` |
| Show resources | names, keys, IDs, URLs | the reads above, for the address's project |
| Open a resource | its address | `resourceKinds[kind]` landing route and parameter (AC-6) with `projectHref` |
| Open a target tab | its address | the kind's tab list from `nav.ts` (`databaseTabs`, `storageTabs`, `functionTabs`) plus the parameter |
| Switch project | its address | `switchHref(usePage().area, id)` |
| Run a page action | action, project, target, href, time | the chosen item, `useProjectId()`, the chosen resource's key, the catalog's page path and "Target passed by", `Date.now()` when `go` runs |
| Consume an intent | role gate, readiness, target | the owning component's own `canChange`, `isAdmin` or `canUpload`, its own query state, and its own address parameter |
| Recents key | account ID | session `account.id` |
| The shortcut label | platform | `navigator.userAgentData.platform`, else `navigator.platform` (`isMac()`) |
| The result count | number of matching items | cmdk's `useCommandState((s) => s.filtered.count)` |
| The modifier of a choice | ⌘, Ctrl | the last capture phase `keydown` or the item's `pointerdown` |
| Theme mark | current theme | `useTheme().theme` |
| Sidebar toggle | presence and action | the shell's `hasSidebar` and `useSidebarState().toggle`, passed to the palette as props |

### Key invariants

- The palette itself calls no mutating endpoint. Every change runs in the owning component, through the same function its button uses (Drop table's plan call and Send test event's send are those functions, as on a click).
- An intent runs at most once, only after the address has shown its page, only in the project and on the target it was made for, only when the component's own role gate allows it, and never more than 10 seconds after its page showed.
- The palette lists an action only when its catalog minimum role is met, and that minimum equals the owner's gate.
- The palette never shows a resource or recent item of a project other than the address's.
- The palette never skips or prefills a confirm.
- Nothing but `orvano:palette:<account id>` is written to browser storage, and nothing reaches the server or the address.

### Security model

Client only, and adds no power: the palette offers what the pages offer for the same role and runs the same functions, and the server checks every call as before (spec 0011). The resource reads are viewer reads the pages already make. Recents hold page keys and resource names and IDs of projects the account can read, keyed by account so a second account on the browser does not see them, and removed on explicit sign out; they hold no secret, token or row data. No intent is ever read from the address, so a link can never make a page open a dialog or send a test event.

### Configuration required

None.

### Critical test scenarios

- Happy path: a developer presses ⌘K on Overview, types "add col", chooses Add column, picks `posts`, and the Schema tab of `posts` opens with the Add column dialog; closing it returns focus to the tab's Add column button. Verifies **AC-1**, **AC-13**, **AC-14**.
- Failure case: an intent made in project A is not run after the address changes to project B, after 10 seconds, after a Back move, or on a table that is gone. Verifies **AC-13**.
- Auth and permission: a viewer's palette lists no change action, and a developer's no admin action; a developer who chooses Delete bucket gets the typed confirm, and no `DELETE` is sent. Verifies **AC-16**, **AC-17**.

## Build plan

Tracer Bullet: one thin thread through shortcut, dialog, catalog, intent and one owning page first, then widen.

1. `src/lib/keys.ts`; the palette with Go to only, the trigger and the ⌘K handler in the shell; one page move works end to end, with the close then move order. Satisfies **AC-1**, **AC-2**, **AC-3**, **AC-4**, **AC-11**.
2. The intent store, the follower and `usePaletteAction`, the catalog type, and two actions end to end: `database.new_table` (no target, `DatabaseFrame`) and `database.add_column` (the target step), with their Playwright tests. Satisfies **AC-8**, **AC-13**, **AC-14**.
3. In place actions: theme, sidebar, copy project ID, the three account intents, new project. Satisfies **AC-12**.
4. Resources and projects with their queries and states; `switchHref`; the "Open … in…" step. Satisfies **AC-5**, **AC-6**, **AC-7**, **AC-9**, **AC-10**.
5. The rest of the catalog, one owner at a time, each gate checked against the catalog; the destructive marks. Satisfies **AC-8**, **AC-16**, **AC-17**.
6. Recents and their clearing; the leave guard bridge; ⌘ or Ctrl Enter. Satisfies **AC-11**, **AC-15**.
7. The accessibility pass and the full Playwright and axe suite. Satisfies **AC-18**, **AC-19**.
8. The docs page and its test. Satisfies **AC-20**.

## Consequences

**Positive**:

- Every page and every page level action is two or three keys away, and the mockups' top bar trigger finally exists.
- No form or confirm is duplicated: a fix to a dialog fixes the palette too.
- No server change, so no contract, SDK or migration work.

**Negative / tradeoffs**:

- About 35 owning components each gain one `usePaletteAction` call; a new page level button must also add a catalog entry, which no test can force from the button side (the AGENTS.md rule and review carry it; the loop test catches the other side, a catalog entry with no consumer).
- The catalog's minimum role is a copy of each owner's gate; a mismatch is caught only by the role tests and by the owner refusing the intent.
- The three area frames render a second instance of their New dialog beside the panel's, because the panel is not mounted while its sheet is closed below 1024px.
- Opening the palette in a project makes up to six list reads; three are shared with pages, three are cached for 30 seconds, and a project with hundreds of buckets shows only the first 200.
- Actions on single list items (a key, a row, a user) stay on their pages.

**Neutral**:

- `shortcutLabel()` and the platform test move to `src/lib/keys.ts`; the switcher's target address becomes `switchHref`.
- The leave guard moves from a click capture to the router's blocker, so it now also guards the project switcher and Back, which it did not before.

## Amendments

- 2026-12-14, during the build: the trigger uses the Button's `secondary` variant (the bordered one); the console's Button has no `outline` (AC-2). Its accessible name is its visible words "Search or run" plus a visually hidden " a command" (the "…" is hidden), not an `aria-label`, so the name starts with what a voice user reads (WCAG 2.5.3, axe `label-content-name-mismatch`).
- 2026-12-14, during the build: cmdk's own filter sorts groups by their best match, which breaks AC-9's fixed group order, so the palette sets `shouldFilter={false}` and filters its rows itself with cmdk's exported `defaultFilter(value, query, keywords)`; the results count (AC-10) counts those filtered rows, not `useCommandState`.
- 2026-12-14, during the build: an item's extra words (", current page", ", table, open now", ", current project", ", current", "Instance") are visually hidden text inside the item, never an `aria-label`, so the name always starts with the visible text (axe `label-content-name-mismatch`); "Destructive." is a `hidden` span the item names only through `aria-describedby` (AC-17). A screen reader may read a short pause before the comma.
- 2026-12-14, during the build: the listbox holds only options (axe `aria-required-children`): a kind's loading line is a disabled `CommandItem` that the keys skip, and the "No results" text sits below the list, outside it (AC-6, AC-10).
- 2026-12-14, during the build: focus goes back after a close by the palette itself (`restorePaletteFocus`: the element that had focus when the palette opened, or the trigger), since the input's `autoFocus` made Radix record the input as the place to return to (AC-3, AC-11).
- 2026-12-14, during the build: an intent's `project` is the address's project for a project page and null for an instance page (Invite member opens Members, an instance page, from inside a project), so the consumer's project check (AC-13) compares like with like.
- 2026-12-14, during the build: the Webhooks list finds an intent's webhook in its loaded rows, else reads it with `client.fetchQuery(webhookQuery(project, id))` (the deliveries view's own query options, now exported); a `404` says "That webhook no longer exists." (AC-13).
- 2026-12-14, during the build: Rename table and Drop table hook into `TableActions`, which only renders for developers and up, so a viewer's intent for them (never offered to a viewer) would expire with AC-13's note instead of being refused at once.
- 2026-12-14, during the build: `isListed()` in `nav.ts` reads `import.meta.env?.DEV === true`, so the palette's page list also loads in the Playwright runner (no Vite env there; a stub is then not listed).
- 2026-12-14, after the review: a leave guard's Cancel now drops the intent that waited on the held move (`dropIntent()` in `LeaveGuard`), instead of letting it wait out the minute of AC-13, so a later move to the same page never opens the dialog by surprise. A same page move (AC-11) focuses the `h1` and announces only once its address commits (`expectArrival` and `takeArrival` in `store.ts`), so a held move moves nothing behind the guard's dialog. `useBlocker` also takes a function read at move time, and the template editor's delete passes its own move through the guard (`LeaveGuard passing`). `usePaletteAction` reads the live intent inside its effect, so a second effect run (StrictMode) finds it taken. The CLI approval and agent consent pages' sign outs clear the account's recents too (AC-15). A webhook read that answers after a project switch is dropped.

## Follow-up

- [x] Spec 0074's follow up "Add ⌘B to the command palette when feature 88 builds it" is done by AC-8; tick it in spec 0074 when this ships.
- [ ] Feature 89 (completeness pass): any page level action it adds gets a catalog entry (the AGENTS.md rule).
- [ ] Later, not v1: server backed search of users, rows and files, and actions on single list items, each its own spec if wanted.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).
