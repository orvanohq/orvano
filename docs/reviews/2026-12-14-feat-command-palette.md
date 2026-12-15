# Review, feat/command-palette, 2026-12-14

**Reviewed by**: Sonnet 5.5 (author on another model)
**Scope**: 67 files, branch vs main
**Verdict**: Changes requested

## Summary
The change adds a command palette for the console. It has a one time in memory intent that the owning page consumes, a per account recents store, and a leave guard rewritten on the router blocker. Quality is high. Every catalog minRole I compared matches the owning component's gate, destructive actions only open the page's own confirm, resource queries are keyed by project with no keepPreviousData, and the tests are thorough. One real defect: the "consumed once, StrictMode safe" guarantee does not hold in `usePaletteAction`, so in dev two runs can fire side effects. A few smaller focus and intent lifetime gaps remain.

## Major
### 🟠 Intent is not consumed once under StrictMode, `console/src/palette/intent.ts:200`
**Problem**: The consumer effect decides from the render time snapshot `intent`, then calls `clear()`. React StrictMode (on in `src/main.tsx`) re runs the effect of a freshly mounted consumer with the same closure. The second run still sees the stale `intent`, passes `due(...)`, and calls `run` (or `onRefused`) a second time. The spec says "clears the intent synchronously ... so StrictMode's second effect finds none"; the code does not do that.
**Why it matters**: Dev only (production builds do not double run effects, and the Playwright suite runs on the built console, so no test sees it). But the actions that fire on a fresh mount are exactly the ones with side effects: `webhooks.send_test` sends two test messages, `database.drop_table` plans twice, `account.sign_out` runs twice, the webhooks rotate and delete fetch twice. It also hides the invariant the spec lists as key.
**Suggested fix**: Inside the effect, re read the live module value (`pending`) and re check `due(...)` against it before clearing, or compare identity with the snapshot and bail if `pending !== intent`. Add a dev mode check or a unit test that mounts a consumer under StrictMode and expects one call.

## Minor
### 🟡 Same page move held by the leave guard still moves focus and announces, `console/src/palette/command-palette.tsx:481`
**Problem**: For a move that keeps the page key (for example template `?key=a` to `?key=b` in the editor), `go` calls `router.push` and then unconditionally `focusHeading()` and `announce(page.title)`. When `LeaveGuard` blocks that push, focus is sent to the `h1` behind the open "Discard unsaved changes?" dialog and the announcer says the page title for a move that has not happened.
**Why it matters**: Breaks focus (WCAG 2.4.3) and gives a false announcement exactly in the guarded case. The tests only cover moves between different pages.
**Suggested fix**: Do the focus and announce only after the location actually commits (for example from the palette's location follower when the address equals the target), not right after `push`.

### 🟡 An intent held by a leave guard survives Cancel for up to a minute, `console/src/palette/intent.ts:29`
**Problem**: After Cancel the intent stays pending (documented in AC-13). If the user then reaches `href` by any other route within 60 seconds (a sidebar click to Database), the dialog opens unrequested. The moment of choice and the open are far apart.
**Why it matters**: Risk (b) in the brief: an intent running when the user did not just ask. Low probability, destructive actions still only open a confirm.
**Suggested fix**: Drop the intent when the blocker resets (call `dropIntent()` from `LeaveGuard`'s Cancel path, or from the palette when the push left the address unchanged) instead of waiting out the minute.

### 🟡 Dirty delete in the template editor relies on a timing path, `console/src/email/leave-guard.tsx:49`
**Problem**: `remove` calls `form.reset(...)` then `router.push(...)` in the same tick. The blocker function was registered with the previous render's `dirty=true`, so the push is blocked and only the `blocked && !dirty` effect lets it through. The ConfirmDialog opens on `blocked && dirty`, so any render where the two states are out of step flashes "Discard unsaved changes?" over a delete that already succeeded. No test covers delete with a dirty form.
**Suggested fix**: Add a test for delete while dirty and Save then move. Consider a ref flag the editor sets before its own `router.push` so the blocker lets that move pass directly.

### 🟡 Webhook rotate and delete resolve after an await with captured project, `console/src/webhooks/webhooks-page.tsx` (the `find` helper)
**Problem**: `find` awaits `fetchQuery(webhookQuery(project, target))`, then calls `setRotating` or `setRemoving`. `WebhooksPage` stays mounted across a project switch (the console's known keepPreviousData style gotcha), so a switch during the fetch would open a dialog for project A's webhook under project B's page.
**Why it matters**: Narrow window, and the server checks the project header, so the likely result is a 404, not a wrong write. Still a wrong target risk the spec says an intent must never have.
**Suggested fix**: After the await, compare the captured project with the current `?project=` (a ref) and drop the result if they differ.

### 🟡 Other explicit sign outs do not clear recents, `console/src/auth/entry/device-approval.tsx:122`, `console/src/agent-authorize/agent-consent.tsx:145`
**Problem**: Both call `signOut(false)` with no account, so the account's recents stay. AC-15 names the account menu and the session gate, so this is within the letter of the spec, but they are explicit sign outs.
**Suggested fix**: Pass the session's account ID there too, or note the exception in the spec.

## Nits
- ⚪ `console/src/database/schema-tab.tsx:36`, `indexes-tab.tsx:30`, `rows/rows-page.tsx:26`, `storage/settings-tab.tsx:242`, `functions/settings/settings-tab.tsx:409`, `project-settings/delete-section.tsx:35`: `enabled: true` relies on the parent rendering the component only for the right role. It is correct today (verified), but a gate passed in explicitly would survive a refactor.
- ⚪ `console/src/palette/recents.ts:59`: the read cache is keyed by raw string only, not account; harmless, but a per account cache would be clearer.
- ⚪ `console/src/palette/command-palette.tsx:432`: `consumeNewTab` is a one line wrapper around `takeNewTab`.

## Strengths
- The catalog minRole values match every owner's gate (developer for change actions, admin for Invite member and Delete project), and the hooks sit inside role gated components.
- Destructive actions only open the page's own confirm; a Playwright test asserts no DELETE is sent.
- Resource and project queries are keyed by project with no placeholder data, and recents filter by the address's project.
- Intent design is careful: project and target checks, arrival tracking, 10 second life, never read from the URL, role refusal announced.
- Recents are keyed per account, validated on read, and cleared on explicit sign out.
- Strong test suite: catalog loop, role tests, leave guard, recents, axe scans.

## Test coverage
Very good for what runs in production mode. Gaps: nothing exercises StrictMode, same page moves under a blocked guard, or template delete with a dirty form. Webhook rotate and delete with a project switch mid fetch is also untested.

## Outcome (the author's follow up, 2026-12-14)

- Major, StrictMode double run: fixed defensively (`usePaletteAction` reads the live intent inside its effect). Not reproduced on the Vite dev server with StrictMode: Send test event, Drop table and New table each ran once with and without the fix, because the palette marks an intent arrived in its own effect, after the consumers' mount effects.
- Same page move under a held guard: fixed; focus and the announcement wait for the address to commit. Test added.
- Intent outliving Cancel: fixed; Cancel drops it. Test added.
- Dirty delete in the template editor: the existing test already deletes with a dirty form; it now also asserts the guard never asks, and the delete passes its own move through the guard.
- Webhook read after a project switch: fixed; a late answer for another project is dropped.
- Other sign outs: the CLI approval and agent consent pages now clear the account's recents.
- Nits: left as they are.
