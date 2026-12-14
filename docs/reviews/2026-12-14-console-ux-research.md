# Console UX research: the main sidebar and a shell audit (input to the Vite SPA migration spec)

Date: 2026-12-13. Method: I read the design system (`docs/design/design-system/README.md`, `tokens.json`), the four mockups, spec 0003, the Dashboard section of `docs/design/spec.md`, and the shell and area frames. I then built a copy of the console in the scratchpad (the repo's `console/out` was not touched) and captured 73 screenshots with the existing `tests/fixtures.ts` API mock. That covers 14 pages at 1440, 1024 and 390 px, in light and dark, plus the mobile drawer, a focus capture and a Tab order trace. Screenshots and the script are in `/private/tmp/claude-501/s/123984752172/scratchpad/ui-research/` (`shots/`, `pw/capture.spec.ts`).

## Summary

The shell is solid underneath. Tokens are applied consistently, both themes hold up, every page has a labelled landmark, current items carry `aria-current`, the drawer traps and returns focus, and there are no raw colours. The weak points are in navigation and layout, not in the components:

- **The rail is icons only and never expands.** Users decode 12 icons through tooltips, which is the pattern NN/g warns against.
- **Every way into a project lands on a placeholder.** The Overview page is a stub ("isn't built yet").
- **There is no project switcher.** The spec and the mockups both show one.
- **The secondary panels (Tables, Buckets, Functions) break down below 1024 px.** They stack above the content, and they scroll away on long pages.
- **Shared patterns are copied page by page.** The tab strip exists in five copies, the date format in 25, and loading and error states vary.

For the migration itself, the biggest risk is losing what Next.js does silently today: announcing a route change to screen readers, resetting scroll, and choosing the rail before first paint.

**Recommended main sidebar behaviour:**

| Width | Pages without a secondary panel | Pages with a secondary panel |
|---|---|---|
| 1280 px and wider | Docked and expanded (240 px, labels) | Docked as the 56 px icon rail |
| 768 to 1279 px | Icon rail; the toggle opens the labelled list as a sheet over the page | Icon rail; the toggle opens the labelled list as a sheet over the page |
| Below 768 px | Today's drawer | Today's drawer |

- **Remembering the toggle:** at 1280 px and wider, a manual toggle is remembered per browser, and separately for "pages with a panel" and "pages without one". The automatic rule stays the default, and the user's last choice wins in each of the two contexts.
- **No hover-to-expand.**
- **Keyboard:** ⌘B or Ctrl+B toggles the sidebar, except while typing in a field.

## Ranked findings

### 1. The main sidebar is always an icon rail (owner priority)

**Problem.** Every signed-in page shows a 56 px icon-only rail with labels only in hover or focus tooltips. That includes the instance pages, which have just four items. Twelve project services as bare icons slow everyone down, and new and occasional users most of all: they must hover each icon to find Webhooks or Logs. Overview (`layout-dashboard`) and the instance Projects icon (`layout-grid`) look almost identical (screenshot `overview-1440-light.png`). Tooltips also do nothing on touch.

**Evidence.**
- `console/src/shell/rail.tsx:30` hard-codes `w-14` with no expanded state.
- `rail.tsx:52-74` puts the label only in `aria-label` and a Radix tooltip.
- `console/src/shell/use-rail.ts:14-28` chooses only which items to show, never a width.
- Spec 0003 AC-8 and the design system README ("a 56px left rail of service icons with labels on hover") fixed this shape.
- No state is stored anywhere (no localStorage or cookie use in `src/shell/`).
- The three panel frames assume the rail is 56 px: `database/database-frame.tsx:25`, `storage/storage-frame.tsx:13`, `functions/functions-frame.tsx:13`.

**What others do.**

| Product | Default | Collapse, memory and peek |
|---|---|---|
| Vercel (new navigation, default for everyone since 2026-02-26) | A "resizable sidebar that can be hidden" | On mobile it becomes a floating bottom bar |
| Railway (2026 dashboard) | A persistent left sidebar | Collapses to icons only and resizes by dragging its border; becomes a bottom tab bar on mobile |
| Neon | Labelled services sidebar | Collapsible since 2025-07-11; services regrouped 2026-08-07 |
| Linear | Expanded sidebar | `[` collapses it fully, as does a click on the border or the command menu (2023). Hover peek: unconfirmed |
| Cloudflare | Sidebar (keyboard shortcuts post, 2026-05-04) | `t s` toggles it, `t m` expands or collapses all menus |
| Stripe | Labelled sidebar with pinned Shortcuts | A collapse control: unconfirmed |
| Grafana | Docked (expanded and pushing content) only at 1200 px and wider; below that it is an overlay | The docked and open states persist in localStorage (`grafana.navigation.docked`, `grafana.navigation.open`), and the stored docked value is ignored below 1200 px. A "peek" undocks it temporarily and re-docks it only if the window is still 1200 px or wider (`AppChromeService.tsx`) |
| Supabase (the outlier, and the closest layout to Orvano: main nav plus a product menu such as the table list) | `expandable`: an icon rail that opens over the page on mouse enter and closes on mouse leave | Users can pick Expanded, Collapsed or Expand on hover, stored in localStorage (`Sidebar.tsx`, `DEFAULT_SIDEBAR_BEHAVIOR = 'expandable'`). Users asked for the hover slide-in to be optional (Discussion #33670), and a bug report says the collapsed rail could not scroll at high zoom (#53403, fixed 2026-11-17) |

- **Where they converge:** a labelled sidebar by default, a visible manual collapse, and the state remembered per browser.
- **Where they don't:** none of these products documents "collapse automatically when a page has a secondary panel". The closest are Supabase (always a narrow rail beside its product menu) and Grafana (it docks only at 1200 px and wider). The owner's rule therefore needs its own clear memory model, below.
- **Guidance:**
  - NN/g, Left-Side Vertical Navigation: "Don't hide the navigation behind icons"; pair icons with labels.
  - NN/g, Icon Usability: "Don't rely on hover to reveal text labels"; labels are "particularly critical" for navigation icons.
  - Material 3 Expressive replaced the navigation drawer with a rail that has collapsed and expanded configurations (secondary sources: 9to5Google and SAP Fiori; the M3 page did not render for me).
  - shadcn's Sidebar already provides `collapsible="icon"`, ⌘B or Ctrl+B, and a Sheet below 768 px.

**Recommendation.**

*States.* The shell has three states, decided by width and by the route:
- `docked-expanded`: a 240 px labelled sidebar that pushes the content.
- `rail`: today's 56 px icons with tooltips.
- `drawer`: below 768 px, today's sheet.

*Defaults (no stored choice):*
- **1280 px and wider** (Tailwind `xl`, close to Grafana's 1200):
  - Pages without a secondary panel are `docked-expanded`. That is every instance page, plus Overview, Auth, Realtime, Webhooks, Email, AI, Logs and Settings.
  - Pages with a secondary panel are `rail`: every Database route including Migrations and SQL, every Storage route, and every Functions route including Secrets.
  - Arithmetic at 1440 px: an expanded sidebar leaves 1200 px for the page. A rail plus a 224 px panel leaves 1160 px.
- **768 to 1279 px:** `rail` on every page. Expanded plus panel at 1024 would leave the grid 560 px, which is too narrow.
- **Below 768 px:** `drawer`, unchanged.

*Deciding "has a secondary panel".* The route says so, not the DOM. In the new router, each route carries a static flag (TanStack Router `staticData: { panel: true }` or a React Router `handle`). The shell reads it before paint and renders the panel in a shell slot between the sidebar and `main` (see finding 4). Settings should join this list if it gets section navigation (finding 9).

*Manual toggle:*
- **Placement and look:** one icon button at the far left of the top bar (`PanelLeft` icon, 32 px, ghost), in the spot where the mobile menu button sits today (`nav-drawer.tsx:42-49`). The toggle is then in one place at every width (WCAG 3.2.3).
- **What it does at each width:**
  - 1280 px and wider: switches between `docked-expanded` and `rail`.
  - 768 to 1279 px: opens the labelled list as a 240 px left Sheet over the page. That is the same component as the drawer: modal, focus trapped, closes on Escape, on choosing an item or on clicking outside. Nothing is remembered at these widths.
  - Below 768 px: opens the drawer.
- **Keyboard:** ⌘B on macOS or Ctrl+B elsewhere does the same as the toggle. It is ignored while focus is in an `input`, `textarea`, `select`, a `contenteditable` element or the code editors (SQL console, template editor), so bold and typing still work. A modifier shortcut is outside WCAG 2.1.4. Show the shortcut in the toggle's tooltip, and add it to the ⌘K palette when that lands.

*What is remembered:*
- localStorage key `orvano:sidebar`, holding JSON `{ "plain": "expanded" | "collapsed", "panel": "collapsed" | "expanded" }`. It is written only when the user toggles at 1280 px or wider, and only the field for the current page kind.
- A missing field means the default for that kind.
- The choice is per browser and per instance (localStorage is per origin). It is not per project or per account: it is a choice about the screen in front of you, and no preferences API exists.
- **Why two fields:**
  - A single global lock (Supabase, Grafana) would switch the owner's automatic rule off after one click.
  - Two fields keep the automatic rule as the default and make each override stick where it was made. A user who expands the sidebar on Database keeps it expanded on Database, Storage and Functions, but still sees it expanded on Logs.

*Resize:*
- Listen to `matchMedia('(min-width: 1280px)')`.
- Crossing below 1280 px switches to `rail` and closes any overlay.
- Crossing back up restores the remembered or default state.

*No hover-to-expand.* Keep the tooltips on the rail. Radix tooltips already meet WCAG 1.4.13: dismissible with Escape, hoverable, persistent. Hover expansion is Supabase's default, but its own users asked to turn it off, NN/g counts it as interaction cost, and it would cover the adjacent Tables panel every time the pointer crosses the rail.

*Expanded look (no new tokens):*
- `bg-surface-subtle` with a right `border-border`, the same as the rail.
- Items 36 px high (`h-9`), with a 20 px Lucide icon at 1.5 stroke, a `text-body` label, `gap-3` and `px-3`.
- Current item: `bg-brand-subtle text-brand-ink font-medium` plus `aria-current="page"` (as `nav-drawer.tsx:99-103` does today).
- Hover: `bg-surface`. Focus: the 2 px brand ring with offset.
- Keep the README order, with hairline separators after Overview, after Sites and after Email. Keep Settings pinned to the bottom.
- The AI item shows the pending approvals count as a `warning-subtle` badge with the number in words for screen readers, for example "AI, 2 pending approvals".
- Remove the "← Projects" back item (`rail.tsx:32-41`): the project switcher in finding 3 and the logo link cover it.

*Motion:*
- A manual toggle animates the width over 150 ms ease-out (the README allows 120 to 160).
- A route-driven change (moving into or out of a panel page) applies instantly. The content is being replaced anyway, and animating a 50-row grid's width causes visible reflow.
- With `prefers-reduced-motion`, nothing animates (the global rule in `app/globals.css:134` already covers this).
- No transition on first paint. In the SPA, read localStorage synchronously in the initial state; there is no hydration to wait for.

*Screen readers and keyboard:*
- The toggle is a `button` named "Sidebar", with `aria-expanded` set to the docked-expanded state and `aria-controls` pointing to the nav's id. The tooltip reads "Collapse sidebar ⌘B" or "Expand sidebar ⌘B". Focus stays on the button after a toggle.
- The nav landmark keeps its name ("Project" or "Instance").
- In `rail`, links keep `aria-label` and the tooltip. In expanded mode the visible text is the name: drop the `aria-label` (WCAG 2.5.3) and drop the tooltip.
- The Tab order is unchanged.
- A collapsed rail that overflows must scroll vertically (`overflow-y-auto`, already at `rail.tsx:30`). Keep it: this is Supabase's #53403 bug.

*Implementation.* Use the shadcn `Sidebar` (`collapsible="icon"`); `globals.css:39-46` already maps the `--sidebar-*` variables to tokens. Then adjust it:
- Set `--sidebar-width: 15rem` and `--sidebar-width-icon: 3.5rem`.
- Drive it through `SidebarProvider open/onOpenChange` from the state machine above.
- Remove its `sidebar_state` cookie write.
- Change its `duration-200 ease-linear` to 150 ms ease-out.
- Render the existing `NavDrawer` Sheet for 768 to 1279 px. Its mobile breakpoint of 768 already matches spec 0003 AC-11.

**Effort and risk: medium.**
- Touches `src/shell/` (rail, drawer, top bar, nav config), the three panel frames, the route config, `shell.spec.ts`, `drawer.spec.ts` and a new `sidebar.spec.ts`. The new tests cover the defaults at 1440, 1024 and 390, the toggle, the memory per page kind, the resize crossing and ⌘B being ignored in a text field.
- Spec 0003 AC-8 and AC-11 and the README's "App shell" line need amending.

### 2. Every way into a project lands on a placeholder page

**Problem.** The project card and New project both open Overview, which is a stub saying "Overview isn't built yet. This page arrives in milestone M9" (screenshot `overview-1440-light.png`). Sites is a stub too, and it sits in the rail. Every first visit, and every project switch, starts on a dead end.

**Evidence.** `projects/project-card.tsx:17` and `projects/new-project-dialog.tsx:77` (`projectHref("/project/overview/", …)`); `shell/stub-page.tsx`; `shell/nav.ts:94-101,143-150`. Spec 0003's rationale chose "All items, stub pages" so the shell could be tested early.

**What others do.** Vercel, Supabase and Neon open a project on a real overview with status and connect snippets. None of the products reviewed ships placeholder destinations in its primary navigation.

**Recommendation.**
- Until Overview ships, open a project on Database: a real page, and the first thing an app needs.
- Hide navigation items whose page is a stub in release builds (a `stub: true` flag in `nav.ts` filtered out by `NavLinks`). Keep them in dev and test builds so the shell tests still cover them.
- When Overview ships, switch the landing back.

**Effort and risk: small.** Three call sites, `nav.ts` and the shell tests.

### 3. No project switcher; switching takes four steps and lands on a stub

**Problem.**
- The top bar shows the project name as static text.
- Moving from `recipes-prod` to `recipes-dev` takes four steps: the back arrow, the Projects page, a card, then the Overview stub. The user then has to find the same page again.
- People who keep separate dev and prod projects (the Projects page itself suggests it) do this all day.

**Evidence.** `shell/top-bar.tsx:76-93` (`ProjectName` is a `<span>`). The spec's Dashboard section calls for "a top bar with instance → project switcher". The TableEditor and Approvals mockups draw `recipes-prod ▾`, and the README's "App shell" line includes it.

**What others do.** Vercel's 2026 navigation keeps "consistent links across team and project levels" and lets you switch "between the team and project versions of the same page in one click". Neon puts a branch picker between project and service navigation. Supabase splits the organization and project sidebars and switches project from the top bar. All of them switch in place rather than through a list page.

**Recommendation.**
- **Control:** replace the name with a switcher button showing "recipes-prod ▾", with the project ID in the tooltip as today. It opens a Popover holding a cmdk `Command`, using the existing `command.tsx` and `popover.tsx`:
  - a search field;
  - the projects, fetched with the existing `useAllProjects()`;
  - a separator, then "All projects" and, for developers and up, "New project".
- **Where it lands:** choosing a project keeps the current area route, for example `/project/logs/`, and drops area-specific parameters (`table`, `bucket`, `function`, `row`, `file`, `run`, `build`). Those name things in the old project.
- **Keyboard:** arrow keys, Enter and Escape come from cmdk and Radix, and focus returns to the trigger.
- **Phones:** below 640 px the button shrinks to the name only.

**Effort and risk: small to medium.** Touches the top bar and a new `ProjectSwitcher`, plus a test that checks the parameters are dropped.

### 4. Secondary panels: they stack above the content on small screens, scroll away on long pages, and live inside `main`

**Problem.**
- **Below 1024 px:** the Tables, Buckets and Functions panels stack above the page. At 390 px the user scrolls past about 370 px of panel before reaching the table (`db-rows-390-light.png`), and the table's `h1` is truncated to "r…" because the header actions refuse to wrap.
- **On desktop:** the panel is not sticky. On a 50-row grid it scrolls out of view with the page.
- **Keyboard:** the panel sits inside `main#main`, so "Skip to main content" lands before the panel. A keyboard user still tabs through New table, every table, Migrations and SQL console before reaching the page's own actions (traced in `taborder-db.txt`).

**Evidence.**
- Stacking below 1024 px: `database/database-frame.tsx:25` and the storage and functions frames, which all use `-m-6 flex … flex-col lg:flex-row`.
- Panel height cap on small screens: `database/table-panel.tsx:39,68` (`max-h-64`) and `storage/bucket-panel.tsx:32,61`.
- Only the rail is sticky (`shell/rail.tsx:30`, `sticky top-12`).
- The skip link targets `main` (`shell/console-shell.tsx:18-22`).

**What others do.**
- Primer's PageLayout keeps the pane beside the content, offers `sticky` with `offsetHeader` for a sticky header, and lets the pane be hidden per viewport size (`hidden: { narrow }`).
- Supabase's product menu is a separate column next to the main nav.
- Vercel and Railway replace side navigation with a bottom bar on phones rather than stacking it.

**Recommendation.**
- **Shell slot:** the shell renders an optional `secondaryPanel` slot outside `main`, as `<nav aria-label="Tables">` (a `nav` landmark, because it navigates). The `-m-6` negative-margin frames go away. The skip link then lands on the page content.
- **1024 px and wider:** the panel is 224 px, `sticky top-12 h-[calc(100svh-3rem)]`, with its own `overflow-y-auto` list, so it never scrolls away.
- **Below 1024 px:** no stacked panel. The page header gets a picker button above the `h1` ("Table: recipes ▾", "Bucket: photos ▾", "Function: hello ▾"). It opens a left Sheet holding the same panel component, including New table, Migrations and SQL console. Closing it returns focus to the button.
- **Header wrapping:** below 640 px the header puts the title on its own row and wraps the actions under it. `PageHeader` already uses `flex-wrap` (`components/page-header.tsx:14`); the table, bucket and function headers should reuse it.

**Effort and risk: medium.** Touches three frames, three panels, the shell layout and three area test files. Do it together with finding 1, since both change the shell's columns.

### 5. Migration parity: route announcements, focus, scroll and first paint

**Problem.** Next.js does four things the SPA will not do unless it is built in:
- It announces client-side route changes to screen readers, reading `document.title`, then the `h1`, then the path.
- It resets scroll on navigation.
- It sets titles from `metadata`.
- It renders the correct rail in prerendered HTML.

Without these, a screen reader user who clicks a rail link hears nothing, and scroll position carries over between pages.

**Evidence.** The Next.js docs ("Route Announcements: … Next.js includes a route announcer by default"); `app/layout.tsx` (title template `%s · Orvano`); spec 0003 rationale ("the rail is decided by the route at build time, so there's no flash").

**Recommendation.**
- **Route announcer:** a polite live region (`role="status"`, visually hidden) in the shell. After each committed navigation it sets `document.title` to "{title} · Orvano" from the route's static data and announces the title.
- **Focus:** move focus to the page `h1` (`tabIndex={-1}`) only when the path changes. Not when only the query changes, because filters, `?row=` and `?file=` live in the query and focus must stay put there.
- **Scroll:** scroll to the top on a path change and restore it on Back (TanStack Router `scrollRestoration`, or React Router `<ScrollRestoration/>`).
- **Theme:** keep the inline theme script in `index.html` so `data-theme` is set before first paint (`shell/theme-script.ts`).
- **Sidebar state:** compute it synchronously from the URL and localStorage on boot.
- **Tests:** add a Playwright test that clicks a rail link and asserts the live region text and the focused `h1`.

**Effort and risk: small, but it is a regression risk if forgotten.**

### 6. Tab strips are copied five times, overflow badly at 390 px, and there are two tab styles

**Problem.**
- The same underline tab strip is written out separately in Auth, Database, Storage, Functions and Email.
- Only Functions scrolls horizontally. At 390 px it hides Invoke, GitHub and Settings with no hint they exist (`functions-fn-390-light.png`).
- Inside that scroll container the `ring-offset-2` focus ring is clipped.
- A second style exists: Radix `Tabs` pills in the email templates section.
- Logs shows its Search and Live modes as two buttons with the selected one in the brand fill (`logs-1440-light.png`). The README says brand is for "one primary button per view".

**Evidence.** `auth-email/auth-tabs.tsx:14-41`, `database/table-page.tsx:158-186`, `storage/bucket-page.tsx:141-169`, `functions/function-page.tsx:179-211`, `email/email-page.tsx:66-100`, `components/ui/tabs.tsx:21-51`, `logs/logs-page.tsx:142-159`.

**What others do.** Primer separates `UnderlineNav` (links between views, `aria-current="page"`, overflow into a "More" menu, scroll arrows on touch) from `UnderlinePanels` (in-page tabs). GitHub's repository tabs use UnderlineNav.

**Recommendation.**
- **One `SectionNav` component** (`items`, `label`, `isCurrent`), used for every area:
  - links with `aria-current="page"` and the existing 2 px `border-brand` underline;
  - `overflow-x-auto` with `scroll-snap-x`, and the current tab scrolled into view on mount (`scrollIntoView({ inline: "nearest" })`);
  - `focus-visible:ring-inset`, so the ring is never clipped;
  - below 640 px, a `bg-surface` fade on the overflowing edge plus a "More" `DropdownMenu` for the tabs that do not fit.
- **One rule for the two styles:** underline links for moving between pages, and the pill `Tabs` (or a Radix `ToggleGroup` with the same look) only for switching views within a page.
- **Logs:** Search and Live become a `ToggleGroup type="single"`, with the selected item in `bg-surface` plus `aria-pressed`, not `bg-primary`.

**Effort and risk: small.** Five files collapse into one component; Logs needs a style change.

### 7. Dates and times use 25 different formatters

**Problem.** The same instant reads differently on every page:
- "Dec 1, 2026, 10:00:00 AM" (Rows grid);
- "3 Dec 2026, 03:00" (Storage);
- "Dec 1, 2026" (Projects);
- relative times only in Members and Approvals.

The README asks for relative times within 24 hours ("3 min ago"), "Nov 27, 14:02" after that, and the full ISO time in a tooltip. Mixed formats slow down scanning in exactly the tables developers read all day.

**Evidence.** There are about 25 call sites of `toLocaleString` or `Intl.DateTimeFormat`, some with an `"en-US"` locale and some with `undefined`: `members/members.ts:24,35`, `ai/approvals/approvals.ts:147-172`, `users/users.ts:307`, `audit-log/audit-events.ts:71`, `project-settings/signing-keys.ts:48`, and 20 more. There is no shared helper.

**Recommendation.**
- **One helper:** `src/lib/time.ts` (`formatWhen`, `formatExact`) plus a `<When value>` component.
  - It renders `<time dateTime={iso}>`.
  - Under 24 hours it shows relative text through `Intl.RelativeTimeFormat` with the browser locale; after that, an absolute short date with a 24-hour time.
  - A Tooltip shows the full ISO time. The element is focusable only inside tables, where the tooltip matters.
  - It uses `tabular-nums`.
- **Refresh:** relative times refresh every 60 seconds through a single shared interval.
- **Exceptions:** the Logs and build-log timestamps stay absolute to the millisecond, in mono.

**Effort and risk: medium (many files), low risk.**

### 8. Loading, error and empty states are inconsistent

**Problem.**
- There are 151 plain "Loading…" strings and almost no skeletons, so lists jump when data arrives.
- The panels' load errors ("The tables could not be loaded.") offer no retry, while 32 other places do offer Try again.
- Empty states take two forms with no rule between them: the bordered `EmptyState` card ("No users yet.", which has a full stop) and a one-line muted text ("No webhooks yet.", "No builds yet.").

**Evidence.** `database/table-panel.tsx:57-64`, `storage/bucket-panel.tsx:50-57`, `components/empty-state.tsx`, `users-page`, `webhooks-page` (screenshots `auth-users-1440-light.png`, `webhooks-1440-dark.png`, `functions-fn-1440-dark.png`).

**Recommendation.**
- **Loading:**
  - Tables and lists show 36 px skeleton rows with the table's own columns, after a 300 ms delay so fast answers don't flash.
  - Cards and forms show a `role="status"` "Loading {thing}…" line.
  - The skeleton uses `bg-surface-subtle` with no shimmer when reduced motion is on.
- **Errors:** one `LoadError` component that shows the API's `hint`, plus a Try again button that refetches. Use it everywhere, including the panels.
- **Empty states:**
  - An empty page or area gets `EmptyState`: `h2` with no full stop, one sentence, one primary action where an action exists, and a code snippet or "Ask your AI agent" prompt where the README calls for one.
  - An empty section inside a card gets one muted line with an inline action.
- Write the rule in the console's AGENTS.md conventions.

**Effort and risk: medium (broad), low risk.**

### 9. Page width and the Settings page

**Problem.**
- Every page is capped at `max-w-7xl` (1280 px), including the tables and streams (Logs, Users, Audit log, Webhooks, Approvals). The README says "tables and editors go full width".
- The opposite problem on forms: on Settings a single 576 px input sits in a 1280 px card.
- Project Settings is one long scroll with about 7 sections and no way to jump between them (`settings-1440-light.png`).

**Evidence.** `max-w-7xl` in 21 places (`logs/logs-page.tsx:123`, `users/users-page.tsx:72`, `audit-log/audit-log-page.tsx:56,195`, `project-settings/settings-page.tsx:32`, …).

**What others do.** Vercel, Supabase and GitHub all give settings a section sub-navigation in a side column.

**Recommendation.**
- **Page widths:** a `Page` container with two widths:
  - `full` for tables, logs and editors (no cap);
  - `form` for settings and forms, capped at 1280 px, with 2-column forms at `lg` and above and a 640 px cap on single fields.
- **Settings:** becomes a panel area with General, Platforms, API keys, Agent tokens, Signing keys, Members and Delete project as panel links, one route each. It then follows the sidebar auto-collapse rule from finding 1.

**Effort and risk: medium.** It needs route changes for Settings; plan it with the migration.

### 10. Filter bars take a third of the screen

**Problem.**
- Logs spends about 250 px on two rows of large labelled controls before the first entry (`logs-1440-light.png`).
- Auth Users repeats the pattern with a separate Search button.
- The README asks for "dense, not cramped".

**Evidence.** `logs/filter-bar.tsx` and `users/users-page.tsx` (screenshots).

**Recommendation.**
- **Toolbar:** one 32 px-high toolbar row: search input first, then compact Select triggers whose value is their label ("Last hour", "All services"), with an `sr-only` label on each.
- **More filters:** the rarer filters (request ID, order) go behind a "More filters" Popover. The audit log already has one to reuse.
- **Search on Enter:** applying a search happens on Enter, with no separate button.
- **Filter state:** active filters show as removable chips, as in the TableEditor mockup's `published = true ×`.

**Effort and risk: small to medium per page.**

### 11. Forms and dialogs

**Problem.**
- Dialog widths are ad hoc. The 37 dialogs use the default `max-w-md` (448 px) or override it with `max-w-lg`, `max-w-2xl` or `max-w-3xl`.
- The longest forms, New table with its columns and the Webhook dialog with its event picker, scroll inside a centred dialog.

**Evidence.** `components/ui/dialog.tsx:48`, `database/new-table-dialog.tsx:199`, `database/column-dialog.tsx:295`, `database/review/migration-review.tsx:67`, `webhooks/webhook-dialog.tsx:154`.

**Recommendation.**
- **A `size` prop on `DialogContent`:**
  - `sm` (400 px) for confirmations;
  - `md` (448 px) for short forms;
  - `lg` (640 px) for multi-field forms;
  - `xl` (768 px) for the migration review.
- **Long forms move to a right Sheet:** New table, Edit column and Add webhook use a 640 px variant of the existing 480 px sheet. This matches the README's "row click opens a side sheet". Footer actions stay sticky.
- **Keep the good parts:** labels above fields, `onCloseAutoFocus` returning focus, typed confirmations.

**Effort and risk: small for the scale, medium for moving forms into sheets.**

### 12. Labels, icons and the top bar

**Problem.**
- The rail item "AI" opens a page titled "Approvals".
- The Overview and Projects icons look alike.
- The approvals badge exists only inside a project, but the README says approvals are "always one click from anywhere".
- The ⌘K palette is still to come (feature 88).
- Two tooltips can show at once on the rail after fast keyboard moves (`focus-rail-1440.png`).

**Evidence.** `shell/nav.ts:170-178`, `shell/top-bar.tsx:41-52`, `shell/approvals-badge.tsx`.

**Recommendation.**
- Label the item "Approvals" until a second AI page exists. The expanded sidebar makes this visible.
- Give Overview `gauge` or `activity` (the mockups use a pulse icon).
- Wrap the rail in one `TooltipProvider` with `skipDelayDuration` so only one tooltip is ever open.
- Keep the right-hand group in the README's order: approvals, ⌘K, theme, account.

**Effort and risk: small.**

### 13. The dark theme is in good shape

**Evidence.** The surface stack (`bg` #0E1116, `surface` #151A21, `surface-subtle` #1C222B) separates the rail, panel and content clearly (`functions-fn-1440-dark.png`, `webhooks-1440-dark.png`, `approvals-1440-dark.png`). Brand and status pairs are pre-checked in `tokens.json`. Nothing failed by eye.

**Only note:** disabled primary buttons are drawn at 50% opacity (`settings-1440-light.png`, Save). WCAG exempts that, but a disabled Save gives no reason. Prefer an enabled Save that validates, or helper text such as "Change the name to save".

**Effort and risk: small.**

## Open questions for the owner

1. **Should a manual toggle be remembered per page kind (with and without a panel), or as one global lock?** Recommended: per page kind (finding 1). A global lock (Supabase, Grafana) would switch the automatic rule off after one click.
2. **At what width should the sidebar dock expanded?** Recommended: 1280 px (Tailwind `xl`). Grafana uses 1200. 1440 would leave common 1366 and 1280 px laptops with the rail.
3. **Should Settings become a panel area with its own section links, and so collapse the sidebar like Database?** Recommended: yes (finding 9).
4. **Should stub destinations (Overview, Sites) be hidden from release builds, and should projects open on Database until Overview ships?** Recommended: yes to both (finding 2).
5. **Should the secondary panel itself be collapsible?** Recommended: not in the migration. Revisit after usage feedback.
6. **Is ⌘B or Ctrl+B acceptable as the sidebar shortcut?** Recommended: yes, ignored while typing in fields and editors.
7. **Should instance pages show pending approvals across projects?** Recommended: later, because it needs an instance-level count endpoint.

## Sources

- **Vercel**
  - New dashboard navigation (opt-in, 2026-01-22): https://vercel.com/changelog/new-dashboard-navigation-available. A resizable sidebar that can be hidden, a mobile bottom bar, the same links at team and project level.
  - Navigation rollout (2026-02-26): https://vercel.com/changelog/dashboard-navigation-redesign-rollout. The new navigation is the default for everyone.
- **Supabase**
  - Sidebar source: https://raw.githubusercontent.com/supabase/supabase/master/apps/studio/components/interfaces/Sidebar.tsx. `DEFAULT_SIDEBAR_BEHAVIOR = 'expandable'`; `open`, `closed` and `expandable` in localStorage; hover opens and leaving closes.
  - Navigation change discussion: https://github.com/orgs/supabase/discussions/33670. Lock the sidebar collapsed or expanded (2025-02-24/25); a user asks for the hover slide-in to be optional.
  - Collapsed rail bug: https://github.com/supabase/supabase/issues/53403. The collapsed rail could not scroll at high zoom; fixed 2026-11-17.
  - Inner Side Menu: https://supabase.com/design-system/docs/fragments/inner-side-menu. A collapsible secondary menu component.
- **Grafana**
  - Navigation pattern: https://grafana.com/developers/saga/patterns/navigation/. Open, closed and docked states; docked pushes the content.
  - Chrome service source: https://raw.githubusercontent.com/grafana/grafana/main/public/app/core/components/AppChrome/AppChromeService.tsx. `grafana.navigation.docked` and `grafana.navigation.open` in localStorage; docks only at `xl` and wider; peek un-docks and re-docks.
  - Theme breakpoints: https://raw.githubusercontent.com/grafana/grafana/main/packages/grafana-data/src/themes/breakpoints.ts. `xl` is 1200.
- **Neon**
  - Collapsible sidebar (2025-07-11): https://neon.com/docs/changelog/2025-07-11.
  - New console layout (2026-08-07): https://neon.com/docs/changelog/2026-08-07. Services at one level; Postgres items in a collapsible group; a branch picker between project and service navigation.
- **Linear**
  - Collapsible sidebar (2023-01-12): https://linear.app/changelog/unpublished-collapsible-sidebar. `[` collapses and expands; a border click; the command menu. Hover peek and memory are not stated (unconfirmed).
- **Railway**
  - Express release docs: https://docs.railway.com/platform/express-release. Collapses to icons; drag to resize; a bottom tab bar on mobile.
  - New dashboard layout (2026-03-20): https://railway.com/changelog/2026-03-20-new-dashboard-layout.
- **Cloudflare**
  - Keyboard shortcuts (2026-05-04): https://developers.cloudflare.com/changelog/post/2026-05-04-keyboard-shortcuts/. `t s` toggles the sidebar; `t m` expands or collapses all menus.
- **Stripe**
  - Dashboard update, May 2024: https://support.stripe.com/questions/dashboard-update-may-2024. Shortcuts for pinned and recent pages. A collapse control is unconfirmed.
- **Appwrite**
  - Console IV announcement: https://appwrite.io/blog/post/announcing-console-iv. shadcn, a ⌘K Command Center, a docs side pane. Sidebar behaviour is unconfirmed.
- **GitHub Primer**
  - PageLayout: https://primer.style/product/components/page-layout/. A pane beside the content; `sticky` with `offsetHeader`; `hidden` per viewport; a resizable pane persisted in localStorage.
  - UnderlineNav: https://primer.style/product/components/underline-nav/. Link tabs with `aria-current`, an overflow menu, scroll arrows on touch.
- **shadcn/ui**
  - Sidebar docs: https://ui.shadcn.com/docs/components/sidebar. `collapsible` offcanvas, icon or none; ⌘B or Ctrl+B; a Sheet on mobile.
  - Sidebar source: https://raw.githubusercontent.com/shadcn-ui/ui/main/apps/v4/registry/new-york-v4/ui/sidebar.tsx. A `sidebar_state` cookie for 7 days; widths 16rem, 18rem and 3rem; `duration-200 ease-linear`.
  - `use-mobile` hook: https://raw.githubusercontent.com/shadcn-ui/ui/main/apps/v4/registry/new-york-v4/hooks/use-mobile.ts. Mobile below 768 px.
- **NN/g**
  - Left-Side Vertical Navigation: https://www.nngroup.com/articles/vertical-nav/. Don't hide navigation behind icons; visible navigation is the gold standard.
  - Icon Usability: https://www.nngroup.com/articles/icon-usability/. Labels always visible, not on hover, critical for navigation icons.
- **Material 3 Expressive** (secondary sources; the official M3 page did not render)
  - 9to5Google: https://9to5google.com/2025/05/14/material-3-expressive-navigation/. The drawer is deprecated in favour of collapsed and expanded rails.
  - SAP Fiori for Android, navigation rail: https://www.sap.com/design-system/fiori-design-android/v26-4/components/m3-standard-components/navigation-rail/usage.
- **W3C and WAI**
  - WCAG 2.2, 1.4.13 Content on Hover or Focus: https://www.w3.org/WAI/WCAG22/Understanding/content-on-hover-or-focus.html.
  - WCAG 2.2, 2.1.4 Character Key Shortcuts: https://www.w3.org/WAI/WCAG22/Understanding/character-key-shortcuts.html.
  - ARIA APG disclosure pattern: https://www.w3.org/WAI/ARIA/apg/patterns/disclosure/. A `button` with `aria-expanded` and an optional `aria-controls`.
- **Next.js**
  - Accessibility: https://nextjs.org/docs/architecture/accessibility. The built-in route announcer reads `document.title`, then `h1`, then the path.
- **Project files**
  - `docs/design/design-system/README.md`, `tokens.json`
  - `docs/design/mockups/*.png`
  - `docs/specs/0003-console-shell-design-foundation/`
  - `docs/design/spec.md` ("Dashboard (Orvano Console)")
- **This session's artefacts**
  - Screenshots: `/private/tmp/claude-501/s/123984752172/scratchpad/ui-research/shots/`
  - Capture script: `/private/tmp/claude-501/s/123984752172/scratchpad/ui-research/pw/capture.spec.ts`
