# Review, claude/console-complete-ec6ae1, 2026-12-22

**Reviewed by**: claude-sonnet-5-6 (author model not stated to the reviewer)
**Scope**: 227 files, branch vs origin/main, including the uncommitted test changes
**Verdict**: Changes requested

## Summary

The change implements spec 0098: the `orvano.json` export, shared parts for focus, paging, read only notes and load errors, a page walk test and a three browser CI matrix. Quality is high: the export port matches `ConfigExport` rule by rule, and the CI gate fails closed. One major problem is on the agent consent page, where a background refetch can silently reset the choices the person made. The rest are smaller.

This review read code only. Nothing was built or run.

## Major

### 🟠 Agent consent form resets itself when the projects read changes state, `console/src/agent-authorize/agent-consent.tsx:244`

**Problem**: `ApproveForm` has `key={projects.status}`. `useAllProjects` keeps the default refetch on window focus, so a refetch that fails while cached data is still there moves the status from `success` to `error`, and a later good one moves it back. Each move remounts the form with its default values.
**Why it matters**: A person picks a project, unticks scopes and ticks dry run only, switches to their editor, comes back while the server is briefly unreachable, and the form silently returns to the requested scopes with dry run off. Allow access then grants more than they chose. No error is shown either, because the list still has projects.
**Suggested fix**: Key the form on whether the project list has ever loaded (`projects.data !== undefined`), not on the query status. Add a test that changes the form, fails a refetch and checks the values stay.

## Minor

### 🟡 Developers are told that only admins see what changed, `console/src/ai/activity/activity-sheet.tsx:126`

**Problem**: The server gives the diff to developers and admins (`AuditEndpoints`, `showDiff`). A developer opening an entry with no recorded diff reads "Only admins see what changed."
**Why it matters**: The statement is false (AC-8, AC-15). The spec's _Copy fixes_ line has the same mistake.
**Suggested fix**: Add the second sentence only for viewers, and correct the spec.

### 🟡 A failed refetch of an empty list now looks like an empty list, `console/src/functions/secrets/secrets-page.tsx:125` and most lists that moved to `isLoadingError`

**Problem**: The full error shows only for `isLoadingError`, and `LoadMore`, which shows later errors, is rendered only in the branch with rows. With cached data of zero rows, a failed refetch shows nothing.
**Why it matters**: Add the first secret, webhook or topic while the following read fails, and the page says there is none. Before this change the error showed (AC-10). `LoadMore` says "Render it always", but most callers do not.
**Suggested fix**: Render `LoadMore` outside the empty or rows choice, or show the refetch error in the empty branch too.

### 🟡 Event types that arrive late can put back events the person removed, `console/src/webhooks/webhook-dialog.tsx:96` and `console/src/functions/triggers/trigger-dialog.tsx:116`

**Problem**: While editing with the types not read, every stored event is in the patterns text. If the person removes one there and the types then arrive (for example after Try again), `form.reset(..., { keepDirtyValues: true })` keeps the edited text but fills the untouched checkboxes from the stored events, including the removed one. `eventsOf` merges both.
**Why it matters**: Save keeps the event the person just removed.
**Suggested fix**: When the patterns field is dirty at the time the types arrive, take the picked events from its current text, not from the stored record.

### 🟡 Enter on Try again in the relation picker does not retry and can clear the value, `console/src/database/rows/relation-picker.tsx:173`

**Problem**: The button sits inside cmdk's `Command`, whose Enter handler calls `preventDefault` and selects the highlighted item. For an optional column that item is "None".
**Why it matters**: A keyboard user pressing Enter on Try again loses the chosen relation and the popover closes.
**Suggested fix**: Stop the Enter keydown from reaching `Command` around the error block, or render the error outside `Command`.

### 🟡 "Nothing more to load." stays after the list changes, `console/src/components/load-more.tsx:38`

**Problem**: `clicked` is never reset. In the domain target's pinned deployment (`console/src/sites/domains/target-fields.tsx:342`) the component stays mounted when the site changes, so the note shows for the new site, also while it is still loading.
**Why it matters**: The note is untrue for a list the person never paged.
**Suggested fix**: Key `LoadMore` or `PinnedDeployment` by the site, and have `LoadMore` show no note while its query has no data.

### 🟡 The project change test cannot fail, `console/tests/export.spec.ts:186`

**Problem**: It moves between projects with `page.goto`, then `goBack`, so each step loads a new document and the state is gone with or without `key={project}`. It also never has an export running, although its name says so.
**Why it matters**: AC-6 and the critical scenario "changing the project drops the result" are not guarded.
**Suggested fix**: Change the project inside the app (the project switcher or client navigation), once after a finished export and once while a read is held.

## Nits

- ⚪ `console/src/project-settings/export/export-section.tsx:46`, the unmount cleanup aborts without resetting state, so under StrictMode in development a run started on mount would stay on "Exporting…".
- ⚪ `console/src/functions/settings/settings-tab.tsx:163`, while runtimes load or fail the value has no matching item, so the placeholder `fn.runtime` probably never shows and the trigger is blank.
- ⚪ `console/tests/export.spec.ts`, the spec's "second page of buckets fails" scenario is tested only as a failed first page of secrets.

## Strengths

- The export port follows the C# builder closely (ordered maps, code unit sorting, `null` kept, the escape table pinned from both sides), and the fixture was widened so it exercises Apple's key, a numeric bucket name and the awkward characters.
- The page walk is typed over `PageKey`, checks requests against `x-orvano-role` and fails each read alone, with a check that stale `quiet` entries are removed.
- The CI gate job uses `always()` and demands `success` from both the build and the matrix.

## Test coverage

Good for the export builder, focus rules, read only notes, loading and failed states. Not covered: the consent page's new refetch and retry branches, a failed refetch of an empty list, event types arriving after an edit, and a real project change during an export.

## After the review

The major, the six minors and the second and third nits are fixed, each finding with a test (`authorize`, `focus`, `export` and `database-row-sheet` specs) except the copy line and the note of a changed list. The first nit stays: it happens only in development, under StrictMode. Writing the test for the late event types found one more bug: Try again inside a form also submitted the form. It is a plain button now.
