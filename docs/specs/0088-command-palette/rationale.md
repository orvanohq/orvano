# 0088. Command palette: rationale

## Context

The design spec promises "a command palette (`⌘K`) that can open any page or run any action", and every mockup draws its trigger in the top bar. The scope's feature 88 is done when "the palette opens any page and runs any action the signed in role is allowed to use". Since spec 0074 the console has one page list (`pages.ts`), one navigation list with role marks (`nav.ts`), a project switcher built on cmdk, and a ⌘B shortcut with a rule for when a shortcut must stay quiet. What it lacks is a way to reach a page three tabs deep, or the button on it, from the keyboard.

The console's actions are many and live in their pages: about 35 page level buttons open a dialog from a `useState` flag, each with its own form (React Hook Form and Zod), its own role gate (`hasRole(useRole(), …)`), and for deletes a typed name confirm or the migration review. Several need a selected thing first (a table, a bucket, a function, a template, a webhook). The server checks every call regardless (spec 0011), so the console's gates exist to avoid offering what will be refused, not to secure anything.

The forces: the console is a browser only app that reaches Orvano only through the public API; every page reads its project from `?project=` and must never show another project's data after a switch (the `keepPreviousData` gotcha); unsaved changes are guarded only for link clicks; WCAG AA with full keyboard use is required on every screen; and the owner answered four product questions: search named resources but not users, rows or files; keep recents per account in the browser; run a page action by opening the page's own dialog; list destructive actions but only behind their confirm.

Without a decision the trigger in the mockups stays unbuilt, and each later page would grow its own shortcuts.

## Options considered

### Option 1: Navigation only

The palette lists pages, projects and resources, and an "action" is a link to the page that holds the button.

**Pros**:
- Smallest build; no change to any page.
- No risk of a palette path that differs from the button path.

**Cons**:
- It does not run any action, so the scope's done line is not met.
- The person still has to find the button after the move.

### Option 2: A client catalog, and page actions run through a one time intent the page consumes (chosen)

Pages come from `pages.ts` and `nav.ts`; actions are a typed data catalog. In place actions (theme, sidebar, account, new project, copy ID) call handlers the shell registers. A page action records an in memory intent and moves to its page, whose component opens its own dialog through `usePaletteAction`.

**Pros**:
- Each dialog, form, gate and confirm stays in one place; the palette only knows what exists and who may use it.
- The intent is not in the address, so a link can never open a dialog, a reload never reopens one, and the browser history stays clean.
- The loop test over the catalog proves every action has a consumer.

**Cons**:
- About 35 components gain a hook call.
- The catalog's minimum role copies the page's gate.

### Option 3: An address parameter (`?do=new_table`) the page reads and clears

Like the existing `?event=` and `?migration=` sheets, the page reads a parameter and opens its dialog, then removes it with `replace`.

**Pros**:
- Reuses a pattern the console already has for sheets.
- Survives a reload, and a person could share such a link.

**Cons**:
- A shared or bookmarked link opens a create or delete dialog for whoever follows it, which is surprising and, for deletes, unwelcome.
- Clearing it needs `replaceState` care (the router's entry key) on every page, and a Back move can bring it back.
- Sheets carry state worth sharing; a one time command does not.

### Option 4: Forms inside the palette

Short actions (New bucket, New topic) take their fields inside the palette.

**Pros**:
- The fastest flow for simple creates.

**Cons**:
- A second copy of every form's schema, errors, dry run and problem handling, which drifts.
- Destructive confirms and the migration review cannot live in a palette list.
- The owner chose the page's own dialog.

## Rationale

Option 2 is the only one that meets the done line without copying any form. The console already separates "what exists" (`pages.ts`, `nav.ts`) from "how it is done" (each page), so the palette joins the first and calls into the second. Keeping the intent in memory rather than the address (Option 3) matters because these are commands, not views: a link that opens "Delete bucket…" for a reader is worse than a link that opens nothing, and the 10 second limit plus the project and target checks make a stale command impossible to fire after a switch, which is the console's known failure (old project data under a new name).

Resource search stays on names the pages already list (the owner's choice), read with the caller's session and cached briefly, so the palette adds no endpoint and sees exactly what a viewer may read. Users, rows and files are left out: they need server search and they are personal data, which would make recents a privacy question.

Recents in `localStorage` keyed by account, not a server preference, follow the precedent of `orvano:sidebar` and `orvano:quickstart`: there is no preferences API, and a palette's recents are about the screen in front of you. Keying by account and clearing on sign out keeps a shared machine from showing one person's tables to the next.

Hidden rather than disabled actions follow the sidebar, which already hides by `minRole`: a disabled item in a search list is noise, and its reason cannot be read in a single line.

## Research notes

A design research pass (a ui-designer agent, 2026-12-14) looked at the palettes of Supabase Studio, Appwrite's Command Center, GitHub, Vercel, Linear, Railway, Neon, Netlify, Cloudflare and Stripe, the WAI-ARIA combobox and modal dialog patterns, and the installed cmdk 1.1.1. Its full notes stay with the session notes (`command-palette-research.md`). What shaped this spec:

- Every product opens a modal search and command list with ⌘K on macOS and Ctrl+K elsewhere, from a search styled button in the top bar too; Ctrl+K on a Mac is a text editing key (cut to the end of the line), so the Mac listens to ⌘K only (AC-1). It works while typing in a field, as Supabase's does.
- cmdk 1.1.1 reads Ctrl+K inside its input as "move up" unless `vimBindings={false}`, which would stop a second Ctrl+K from closing the palette (AC-3). cmdk has no live region of its own, so the result count needs one (AC-10).
- Content is scoped to where you are: pages, create actions and a light search over your own resources, filtered from data the page already holds. No product runs destructive work straight from the palette; they open the page's confirm or only navigate. The research suggested leaving deletes out of v1; the owner chose to list them behind their confirm (AC-17), which the products that list them also do.
- The research suggested `?intent=new` in the address for create actions. This spec keeps the intent in memory instead (Option 3 above explains why: a link must never open a create or delete dialog).
- Two existing shell gaps surfaced: the unsaved changes guard catches only link clicks, so `router.push` (the project switcher today, the palette tomorrow) skips it; and a move that changes only the query (another table) gets no announcement or focus move. AC-11 fixes both for the palette, moving the guard to React Router's `useBlocker`.
- The 220px trigger fits from 1024px even beside the approvals badge; below that only an icon fits (390px leaves 38px free) (AC-2). Items 44px tall on touch screens.
- Products disagree on recents (none documents where they keep them); per account in `localStorage`, cleared on sign out, matches the console's other browser stores (AC-15).
