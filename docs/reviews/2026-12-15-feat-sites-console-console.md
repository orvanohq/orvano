# Review, feat/sites-console (console part, commit 8ca93594), 2026-12-15

**Reviewed by**: Sonnet 5.5 (author on Opus 5.5)
**Scope**: about 50 files (console/src/sites, src/github, src/lib/build-log, palette, router, overview, approvals, tests), one commit on feat/sites-console
**Verdict**: Changes requested

## Summary
The Sites area, Domains page, shared build log reader and shared GitHub pickers follow the spec closely: states come from the shared components, times go through `<When>`, tenant links go through one `TenantLink` (http or https only, `noopener noreferrer`), the one `LeaveGuard` covers both env forms, and palette actions are wired with `usePaletteAction`. One real gap: GitHub "Deploy now" leaves the user on a Deployments list that never refetches, while the status line says the deployment will show there. The rest are minors.

Deliberate deviations judged:
- `?started=<commit7>`: sound given `site_github_link.deploy` answers only branch, commit and target. The idea is right; the follow up is missing (Major below).
- Routing records show the domain as Name: sound. `RoutingRecord` in the contract has only `record_type` and `record_value`, so the domain is the only name available.
- Detail sheet reads `domain.get`: sound. It works for a deep link past the loaded pages, and `domainsKey` is a prefix of the `one`, `all` and `pages` keys, so one invalidation refreshes all of them.
- One `LeaveGuard` for both env forms: sound, since a router holds one blocker. Each form reports its dirty flag and the tab ORs them.

## Major
### 🟠 Deploy now leads to a list that never shows the new deployment, `console/src/sites/github/github-tab.tsx:175` and `console/src/sites/deployments/deployments-tab.tsx:74`
**Problem**: `site_github_link.deploy` only queues a job, so the deployment row does not exist yet when the page navigates. The Deployments tab says "It shows below once its download begins", but `useDeploymentsQuery` polls only while a loaded deployment is queued or building (`sites.ts` `anyActive`). With none active, nothing refetches until a window focus or a reload. AC-10 wanted the new deployment's sheet; the deviation drops both the sheet and any follow.
**Why it matters**: The main action of the tab ends on a page that looks as if nothing happened, and the status line makes a promise the page does not keep.
**Suggested fix**: While `?started=` is present, poll the deployments list (every 3 seconds, at most about 60 seconds) until a deployment whose `git.commit` starts with that value appears. Then open its sheet (`?deployment=`) or drop `started` from the address. Stop polling when the tab is hidden, and add a test that the row appears after a later poll.

## Minor
### 🟡 `?started=` is shown as typed, `console/src/sites/deployments/deployments-tab.tsx:74`
**Problem**: Any string in the link is written into the status line ("Started a deployment of commit <anything> from GitHub"). React escapes it, but a crafted link can put arbitrary sentences in a trusted looking console message.
**Suggested fix**: Accept it only when it matches `^[0-9a-f]{7}$`, else show nothing. Clear it from the address once shown or acted on.

### 🟡 Size column follows the site's current framework, not the row, `console/src/sites/deployments/deployments-tab.tsx:137,265,312`
**Problem**: `isStatic` comes from `site.framework`. After a framework change (AC-11 allows it) old static rows lose their size and file count, and old Next.js rows show a size that means little.
**Suggested fix**: Decide the cell per row from `d.kind`, and show the column when any loaded row is static.

### 🟡 A failed link read hides the alias list, `console/src/sites/previews/previews-tab.tsx:50`
**Problem**: `link.isError` is checked before the aliases, so a failure of `site_github_link.get` (a 5xx) blocks aliases that loaded fine.
**Suggested fix**: Show the aliases whenever they loaded, and use the link only to choose the empty state words.

### 🟡 Pickers cap the choices to the first page, `console/src/sites/domains/target-fields.tsx:124,274`
**Problem**: The site select reads the first 50 sites and the pinned deployment select the first 20 deployments. A site or a ready deployment beyond that cannot be chosen. A saved value outside the page is kept only through the fallback items.
**Suggested fix**: Read every site for the select (as `useAllDomains` does) and fetch more deployments (or a Load more item) for the pin.

### 🟡 Empty failing view with more pages shows an empty table, `console/src/sites/domains/domains-page.tsx:131`
**Problem**: With `?filter=failing`, if page one has no failing domain but `hasNextPage` is true, the table renders with no rows, only Load more.
**Suggested fix**: Say "No failing domains in the pages loaded" above Load more, or load pages until a failing one is found.

### 🟡 Env forms do not notice a changed site, `console/src/sites/environment/environment-tab.tsx:165`
**Problem**: Rows are seeded once from `site[which]`. If another member saves meanwhile, this form still holds the old map and its save replaces the whole map (spec 0076 AC-3), silently undoing the other change.
**Suggested fix**: Compare the stored map with the one the form started from. When they differ and the form is clean, reseed. When it is dirty, say the stored values changed.

### 🟡 Change link overwrites a kept branch, `console/src/sites/github/link-form.tsx:174`
**Problem**: Picking the repository sets the production branch to its default branch, even when the person is changing a link and re-picks the same repository or has typed a branch.
**Suggested fix**: Prefill only while the branch field is untouched or empty.

### 🟡 `done` flags can outlive a dialog, `console/src/sites/deployments/deploy-dialog.tsx:147` (same pattern in `add-domain-dialog.tsx:119` and `new-site-dialog.tsx:115`)
**Problem**: `setDone(true)` is cleared only in `onCloseAutoFocus`. If that never fires, the next cancel skips its focus return.
**Suggested fix**: Clear the flag when the dialog opens.

### 🟡 Missing tests for the new follow ups
**Problem**: There is no test for the polling after Deploy now, an upload Cancel, a pinned deployment target, the `domain.verify` 429 words (the 429 appears only in a list fixture), or focus return from a deep linked sheet.
**Suggested fix**: Add them with the Major fix.

## Nits
- ⚪ `console/src/sites/previews/previews-tab.tsx:103`, a pull request alias with no number renders "Pull request #".
- ⚪ `console/src/sites/domains/domain-sheet.tsx:189,209`, fixed heading ids (`txt-heading`, `routing-heading`) would clash if two sheets ever mounted; use `useId`.
- ⚪ `console/src/sites/env`: values for developers are plain multi line text areas; a production secret typed there is visible on screen (spec says read only for viewers, so this is a note, not a defect).

## Strengths
- One `TenantLink` and `tenantUrl` for every tenant address, with a test of the unsafe case; the GitHub repository link is built from `full_name` and checked by `safeGitHubUrl`.
- The build log follower moved into `src/lib/build-log/` generic over its read call, with the sheet's source null until the deployment is known to have a build, so a static deployment never reads logs.
- Error handling is consistent: `isStale` refetches after 409 and 422, field codes land on fields, a 404 on delete counts as deleted, and Remove or Delete confirms name what goes.
- Focus is handled with care (opener refs, heading fallback, a landing heading after a delete). Axe runs on every page, tab, sheet and dialog in both themes.

## Test coverage
Configured (Playwright and axe, the full console suite passed). The new spec covers AC-1 to AC-12 and AC-18 well, including viewers, the Overview link (AC-13) and the palette catalog loop (AC-14). The gaps are listed under Minor: nothing proves the page follows a GitHub Deploy now to its deployment, and upload Cancel, pinned targets and the verify cooldown wording are untested.
