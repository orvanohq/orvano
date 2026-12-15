# Verify: command palette · spec 0088

Run on the built console (`pnpm --filter @orvano/console build`, then Playwright starts `scripts/serve-export.mjs` on port 3100) against the API mock in `tests/fixtures.ts`. Nothing in this feature calls a new endpoint, so the mock answers every read the pages already make. Verified 2026-12-14 on `feat/command-palette`.

## UI / manual

- [x] Press Ctrl+K (⌘K on macOS) on a project page, in the project Name field and in the SQL editor's Query box → the palette opens; the same keys close it and focus returns to the field → AC-1
- [x] On macOS (platform `MacIntel`) Ctrl+K does nothing and ⌘K opens it; Shift+⌘K leaves an open palette open → AC-1
- [x] With the project switcher or the Change password dialog open, press the shortcut → nothing opens, the dialog stays → AC-1
- [x] Press the shortcut on the not found page and on `/console/kit/` → it opens; on the sign in and setup pages → nothing, and no trigger → AC-1
- [x] At 1440px the top bar shows the trigger (220 by 32px, "Search or run…", "Ctrl+K" or "⌘K") before Theme and the account; its name is "Search or run a command", `aria-keyshortcuts` `Control+K` or `Meta+K`, `aria-haspopup="dialog"`; at 375px it is a 32px icon button → AC-2
- [x] Click the trigger → a 640px dialog at 15vh (135px of 900), list at most 60vh, the input focused, empty, named "Search or run a command" with the placeholder "Search or run…"; the hidden title and description read as specced; Escape closes and focus goes back to the trigger; a click on the scrim closes it → AC-3
- [x] At 375px the dialog is full width at the top; under reduced motion it opens with no animation (`0s`) → AC-3, AC-18
- [x] As an admin, choose every Go to item in turn → each page opens with its title → AC-4
- [x] Type "posts", choose "Open posts in…", then "posts › Indexes" → the Indexes tab of posts → AC-5
- [x] Type "posts" → tables show only with text; switch project → the other project's tables, not the first's → AC-6, AC-7
- [x] With more than 200 buckets → 200 items, the line "Showing the first 200 buckets. Open Storage for all." after 5 reads of 50; a failed functions read → "Could not load functions. Try again", which reads again → AC-6
- [x] Type "recipes" → both projects, the current one named ", current project"; choose the other → its Overview → AC-7
- [x] Every catalog action, run as an admin from Overview → its page's own dialog, request or effect (`effects` in `tests/palette.ts`) → AC-8, AC-12, AC-13
- [x] Type "sidebar" → Toggle sidebar shows the "Ctrl+B" key → AC-8
- [x] Empty query on the Database page → Go to starts with Database, Migrations, SQL console, then the rest; Home and End select the first and last item → AC-9
- [x] Type "zzzz qqqq" → "No results for “zzzz qqqq”." and the count says "No results"; "audit log" → "N results" → AC-10
- [x] Choose "logs" → the Logs page, its title announced and the `h1` focused; from the posts Rows tab choose the table authors → the `h1` "authors" takes focus and the palette announces the title → AC-11
- [x] With unsaved changes in a template, run New table → "Discard unsaved changes?"; Cancel stays with the text kept; Discard moves and opens New table; the project switcher asks too → AC-11
- [x] Hold Ctrl (or ⌘) and press Enter on Logs → a new tab on the Logs page, the palette stays open → AC-11
- [x] Run the theme actions, Toggle sidebar and Copy project ID → the stored theme changes, the sidebar collapses, "Project ID copied" (or the ID) is announced → AC-12
- [x] Run Send test event on a webhook that is off → "You cannot send test event here.", no request; go Back before the page is ready → nothing runs; switch project before it is ready → nothing runs; a page that never gets ready → "Send test event could not open. Try again from the page." after 10 seconds → AC-13
- [x] Run Add index → the step "Add index. Choose a table" with posts first, named "posts, table, open now"; Escape goes back with the query; Backspace in the empty box goes back → AC-14
- [x] Open Logs, reload → Recent shows Logs; on an instance page it is hidden; another account sees none; Sign out removes the stored key → AC-15
- [x] As a viewer → no change action, pages still listed; as a developer → no admin action or page; a `403` `auth.role_required` while the palette is open → the session is read again and New table leaves the list → AC-16
- [x] Type "delete bucket" → "Delete bucket…" with a trash icon in the destructive colour, the text in ink, described "Destructive."; run it → the "Delete photos?" confirm and no `DELETE` → AC-17
- [x] Axe with the palette open, in the target step and with no results, in light and dark, at 1440 and 375px → no violations; the step chip reads "Step: Add column" → AC-18
- [x] The docs page `/docs/start/command-palette/` lists every catalog action with its lowest role (the website test reads `actions.ts`), passes axe in both themes, and sits after The project overview → AC-20

## Commands

- [x] `pnpm --filter @orvano/console exec playwright test` → 991 passed (the whole console suite, before the last added test) → AC-19
- [x] `pnpm exec playwright test tests/palette.spec.ts tests/a11y.spec.ts tests/email-templates.spec.ts tests/switcher.spec.ts` → 140 passed → AC-19
- [x] `pnpm --filter @orvano/website exec playwright test -g "command palette"` → 4 passed → AC-20
- [x] `tsc --noEmit`, `eslint src tests` in `console/`, `pnpm --filter @orvano/website lint` → clean

## Acceptance criteria coverage

- AC-1 ✅ `palette.spec.ts` opening and closing, where the shortcut works; macOS keys, not found, kit and setup in the evidence run
- AC-2 ✅ trigger attributes, size, order and the 375px icon in the evidence run; axe on the name
- AC-3 ✅ geometry, input, description, scrim close, focus return (`palette.spec.ts` and the evidence run)
- AC-4 ✅ every page item loop; role lists
- AC-5 ✅ "Open posts in… lists its tabs"
- AC-6 ✅ resources by project; the 200 cut and a failed kind in the evidence run
- AC-7 ✅ projects with text, the current one named, the switch target
- AC-8 ✅ the catalog loop (38 actions); the ⌘B key
- AC-9 ✅ area first order, Home and End, group order
- AC-10 ✅ no results text and the announced count
- AC-11 ✅ moves, the same page move, the leave guard both ways, the new tab
- AC-12 ✅ in place actions in the catalog loop
- AC-13 ✅ intents: refused, moved away, another project, expired
- AC-14 ✅ the target step, Escape, Backspace, "open now"
- AC-15 ✅ recents test
- AC-16 ✅ viewer and developer lists; a role change while open
- AC-17 ✅ the destructive test; icon colour only
- AC-18 ✅ the axe scans; reduced motion
- AC-19 ✅ the suite as specced
- AC-20 ✅ the docs page and its test

## Evidence

The screenshots and the two evidence ledgers (`ledger-*.json`, `ledger2-*.json`) from this run were saved in the session's scratch folder, not the repo; the evidence specs ran on the built console and were not committed.
