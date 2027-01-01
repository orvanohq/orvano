# 0056. Email templates, scheduling and log: reusable templates with your own variables, sends that wait for their time and still check who made them, and a delivery log in the console and the API

**Date**: 2026-12-11
**Status**: Accepted

> Amended 2026-12-13 by [spec 0067](../0067-mcp-full-tool-set/index.md): `email_template.test` admits agents with `email.write`: the email goes to the issuer's account address, the answer is `TemplateTestBody` with `to` null for an agent (and the address redacted from an SMTP refusal), at most `Email:Templates:AgentTestsPerHour` an hour.

> Amended 2026-12-13 by [spec 0070](../0070-full-cli-command-set/index.md): the handoff row 67 is done. `orvano email templates ...` and `orvano email sends list|get|cancel` are generated, and `email send` takes `--send-at`.

> Amended 2026-12-14 by [spec 0075](../0075-config-as-code/index.md): handoff row 66 is done: app email templates are in `orvano.json` (`email.templates`, by key).

## Summary

This spec finishes the app email of spec 0054. A project can keep reusable email templates, each with its own `{{variables}}`, preview them live in the console and send a test to yourself. A send can use a template (or inline content) with values for those variables, and can go out now or at a time up to 30 days ahead, until which it can be canceled. Because a scheduled send acts later for whoever made it, it goes out only if, at its time, the key that made it is not revoked and the member who made it may still send. The console gains Templates and Log tabs and a richer Send tab, and a backend can read how each recipient of a send fared. For building, this means one new table and six new `email.sends` columns, one new ID, a small read only seam to Projects, 14 new operations and changes to five, and the console pages.

## Requirements

**User stories**:
- As a backend developer, I want to keep my email content in named templates with variables such as `{{order_id}}`, so that my code sends `template: "order-shipped"` with values instead of carrying HTML around.
- As a developer in the console, I want to write a template, see it rendered as I type, and send a test to my own inbox, so that I know how it looks before users get it.
- As a developer, I want to schedule a send for a later time and cancel it before then, so that a newsletter goes out Monday at 9 without me pressing a button.
- As a project admin, I want a scheduled send to stop when the key that made it is revoked or the person who made it has left, so that revoking access really stops what that access set in motion.
- As someone supporting users, I want a log of every email the project sent, with its status and the SMTP error, filterable by user and send, so that I can answer "did my email arrive?".
- As a backend developer, I want to read how each recipient of a send fared, so that I can retry or flag the ones that failed.

**Acceptance criteria** (the contract, each one checkable on its own):

*Templates*

- **AC-1**: `POST /v1/templates` (`template.create`, `server`, scope `email.write`) and its console twin `POST /v1/email/templates` (`email_template.create`, developer) take `key` (required, the topic key rule `^[a-z0-9][a-z0-9_-]{0,62}$`), `name` (required, 1 to 100 characters, no control characters), `description` (optional, at most 500 characters, no control characters except line breaks), `subject` (required, 1 to 200 characters, one line), `text` (required, 1 to 50,000 characters) and `html` (optional, 1 to 100,000 characters), none of the three with the character U+0000 (2027-01-01), and answer `201` with the template and `Location`. A template answers `id` (`tpl_`), `key`, `name`, `description`, `subject`, `text`, `html`, `variables`, `topic_only`, `created_at` and `updated_at`. A taken key answers `409` `email.template_exists`; a project with `Email:Templates:MaxPerProject` templates (default 200) answers `409` `email.template_limit_reached` (creates take a per project advisory lock before counting). It writes `email_template.created` and its audit row.
- **AC-2**: The subject, text and HTML may use `{{ name }}` (spec 0017's pattern: a name of `a` to `z` and `_` only, so `{{order_id2}}`, `{{OrderId}}` and `{{order-id}}` are not variables and stay as written) for the four built in variables (`app_name`, `email`, `topic_name`, `unsubscribe_url`) and for custom variables: any other name of 1 to 40 characters. A longer name, or more than 50 distinct custom names across the three fields (counted on the whole template after a `PATCH`), answers `400` `request.validation_failed` on the field. `variables` answers the custom names the template uses, sorted; `topic_only` is `true` when it uses `topic_name` or `unsubscribe_url`. The console's editor and compose warn about a `{{ … }}` that is not a variable.
- **AC-3**: `GET /v1/templates` and `GET /v1/email/templates` (`template.list`, `email_template.list`; `email.read`, viewer) page templates by `key` then `id`, each item without `text` and `html`; `GET .../{key}` (`template.get`, `email_template.get`) answers one template, or `404` `email.template_not_found`. `PATCH .../{key}` (`template.update`, `email_template.update`; `email.write`, developer) changes `name`, `description` (`null` clears it), `subject`, `text` and `html` (`null` clears it), with the rules of AC-1 and AC-2; the key never changes. An empty `PATCH` answers `400`; a `PATCH` that changes nothing answers `200` with no event; a change writes `email_template.updated` naming the changed fields; the last write wins (no precondition). `DELETE .../{key}` (`template.delete`, `email_template.delete`) answers `204` and writes `email_template.deleted`; an unknown key answers `404`. No edit or delete changes a send already made (AC-6). An agent token with `email.write` may create, edit and delete templates (they mail no one; every change is audited).
- **AC-4**: `POST /v1/email/templates/{key}/test` (`email_template.test`, developer) sends the saved template at once to the caller's own account email through the project's effective SMTP settings (spec 0054, AC-22), exactly as `auth_template.test` does (spec 0017, AC-10: the same answer, no message row, no event). It takes an optional `variables` object (AC-7's rules: names, sizes and no NUL; a custom name with no value renders as `[name]`, and an entry the template does not use is dropped). The built in values are the project's name, the caller's address, `Sample topic`, and `{public url}/console/unsubscribe/#token=sample` (a link whose page says it no longer works). Errors: `404`, `409` `email.smtp_not_configured`, `502` `email.send_failed` with the SMTP error.

*Sending with templates and variables*

- **AC-5**: `email.send` and `email_send.create` (spec 0054, AC-10) take exactly one of `template` (a key) and inline content (`subject` and `text`, optional `html`); both, neither, or a template with any of `subject`, `text` or `html` answer `400` `request.validation_failed`. An unknown template answers `404` `email.template_not_found`. A `topic_only` template in a send to `user_ids` answers `400` on `template`.
- **AC-6**: A send with a template copies the template's subject, text and HTML into the send when it is made and records the key (`template` in the answer); editing or deleting the template later changes nothing about that send, scheduled or not.
- **AC-7**: `variables` (optional) is an object of at most 50 entries: each name a custom name of AC-2 (a built in name answers `400`: "Orvano sets {{email}} itself."), each value a string of 0 to 10,000 characters with no NUL character, all values together at most 100,000 characters. Every custom name the content uses must have a value: otherwise one `400` error on `variables` with code `missing_variable` names every missing one, sorted, once each. Entries the content does not use are dropped, never stored (but a built in name, a bad name or a bad value answers `400` even when unused; all errors are reported together). An empty string is a value and renders as nothing. Inline content follows the same rule, so spec 0054 AC-11's "any other name answers `400`" becomes "any other name needs a value in `variables`"; a topic only name in a send to users still answers `400`.
- **AC-8**: Each message renders its send's content once for its recipient with the built in values of spec 0054 (AC-15) and the send's variables, in one pass: an inserted value is never read again as a template (a value holding `{{email}}` arrives as those characters), it is HTML encoded in the HTML part (quotes included, so it cannot leave an attribute), kept as is in the text part, and in the subject every control character and Unicode line or paragraph separator (U+0085, U+2028, U+2029) becomes a space (this widens spec 0017's subject rule for every template). A value never reaches `From`, `To`, `Reply-To` or the list headers, which come only from settings, the recipient and the token. The topic footer and headers of spec 0054 (AC-18) still apply.

*Scheduling*

- **AC-9**: `send_at` (optional, an RFC 3339 time with any offset, stored in UTC) on both send operations: left out, the send goes now and `send_at` is its `created_at` (one `TimeProvider` read). Given, it must be after that read and at most 30 days after it (`400` otherwise); a time a few seconds ahead is fine. The send answers `template`, `send_at` and `canceled_at`, and its `status` is `canceled` when canceled, else `scheduled` while it has not been dispatched and `send_at` is in the future, else spec 0054's `queued`, `sending` and `done`. A canceled send keeps `recipients.estimated`, has 0 in the other counts and gives its reason in `error`. Every send, topic or users, empty or not, is inserted with `expanded` false and its fan out job queued with `RunAt = send_at` (a topic send with an estimate of 0 no longer ends at once, so a scheduled send to a topic empty today still reaches its subscribers of `send_at`); a dry run answers the send it would make, with its ID and status, and queues nothing.
- **AC-10**: The daily recipient limit (spec 0054, AC-12) counts sends by `send_at`, over half open windows `[t, t + 24h)`: a send is refused when some 24 hour window holding its `send_at` would hold more than `Email:Sending:DailyRecipientLimit` recipients, counting the stored `estimated` of every send of the project that is not canceled. Only windows that start at a send's `send_at` in `(send_at − 24h, send_at]` need checking (any other window holding it can slide right to such a start without losing a send). The `429` `detail` is "This send is larger than the daily limit of {N} recipients." when the estimate alone passes; otherwise "The project may send to {N} recipients in any 24 hours, and sends within 24 hours of {send_at} already use {M}." where M is the fullest window's sum without this send, followed, for a send now with no send scheduled ahead in that window, by spec 0054's "Room for this send frees up at {time}." from its walk over the past sends.
- **AC-11**: When the fan out job runs for a send that has not been dispatched, it dispatches first, before any message row. A run before `send_at` (a clock step between processes) asks to be retried at `send_at`; a run more than 24 hours after `send_at` cancels it ("The send could not start within 24 hours of its time.", reason `too_late`). Otherwise it checks that the send is not canceled, that its creator may still send (`IActorStanding`: a key still exists in the project, is not revoked and holds `email.write` by the rule the scope marks use, whatever its expiry; a console member still belongs to the project's organization with role developer or admin), and, for a topic send only, counts the topic's `subscribed` rows with `updated_at` at or before `send_at` again; when that count is larger than the stored estimate, it checks the limit again for this send's growth only (the other sends with their stored estimates). Passing records `dispatched_at` and the new count as `estimated` and goes on with spec 0054's batches (with no recipients, the send ends `done` at once). Failing cancels the send with `error` ("The key that made this send was revoked." / "The member who made this send can no longer send." / "The daily sending limit was reached when this send was due.") and writes `email_send.canceled` (actor `system`, reason `creator_lost_access` or `limit_reached`). A standing read that fails is retried, never taken as yes; when the job's last attempt fails before dispatch, the send is canceled (reason `dispatch_failed`, "The send could not be started."), so it never stays `queued`. Every send goes through this, sent now or scheduled. The project's SMTP settings are not checked again here: each message reads them, as spec 0054.
- **AC-12**: A topic send's recipients are its topic's users whose row is `subscribed` with `updated_at` at or before `send_at` (spec 0054's snapshot rule, now at `send_at` instead of `created_at`; the dispatch count and every batch use this same rule), still checked again right before each message (spec 0054, AC-16); a message gives up 24 hours after `send_at`.
- **AC-13**: `POST /v1/emails/{send_id}/cancel` (`email.cancel_send`, `email.write`) and `POST /v1/email/sends/{send_id}/cancel` (`email_send.cancel`, developer) cancel a send that has neither been dispatched nor ended: `canceled_at` is set, `email_send.canceled` (reason `caller`) and its audit row are written, and the answer is `200` with the send. Any caller who may send in the project may cancel any of its sends. An already canceled send answers `200` with nothing written; a dispatched or ended one `409` `email.send_not_cancelable`; an unknown one `404` `email.send_not_found`; a dry run answers the canceled send and writes nothing. A canceled send does not count against the limit; its queued job stays and ends without sending when it runs. An agent token with `email.write` may cancel (it mails no one); a real send stays a dry run for agents, scheduled or not (spec 0054, AC-13). No operation here carries an MCP mark (feature 76).

*Delivery log*

- **AC-14**: `email_message.list` (spec 0017, AC-15; spec 0054, AC-17) gains the optional filter `user_id`, and its items keep `to`, `status`, `attempts` and `error`. The console's Log tab reads it.
- **AC-15**: `GET /v1/emails/{send_id}/messages` (`email.list_messages`, `server`, `email.read`) pages one send's messages newest first (`created_at`, then `id`), with an optional `status` filter (`queued`, `sent`, `failed` or `skipped`; another value answers `400`). An item answers `id`, `user_id`, `status`, `attempts`, `error`, `created_at`, `updated_at` and `sent_at`, and no address. A send with no messages yet (scheduled, canceled, empty) answers an empty page; an unknown send answers `404` `email.send_not_found`. A deleted user's messages are already gone (spec 0027).
- **AC-16**: Before a send message's SMTP error is stored or logged, every occurrence of its recipient's address in it (any letter case) becomes `<recipient>`, and so does the address's local part when it has 4 or more characters; the result keeps spec 0017's 1,000 character cap. The job logs only that redacted text and the exception's type, never the exception object, so neither list, no log line and no event can carry the address through the error. Auth email errors (spec 0017) are unchanged: they appear only to members, beside the address.

*Everything*

- **AC-17**: Access: a user token or guest on any operation here gets `403` `auth.forbidden` (or `401` with no credential); a key without the scope `403` `auth.scope_required`. Every `management` operation carries its role mark and `.RequiresProject()` and none carries `.AllowsAgents`; `RoleCoverageTests`, `ScopeCoverageTests` and the role matrix pass. Every `POST`, `PATCH` and `DELETE` honors `Idempotency-Key` and `Orvano-Dry-Run`; a dry run writes, queues and sends nothing (the template test included, which then answers as if sent).
- **AC-18**: When `project.deleted` arrives the project's templates go with the rest of its email rows. The daily trim removes sends whose `send_at` is older than `Email:Messages:Retention`, with their messages. Recording a dispatch (`dispatched_at` and the counted estimate) writes no event (part of the fan out's progress, a named exception of spec 0054); every cancel writes its event.
- **AC-19**: With the app's logs at `Debug`, across a template create, edit and test, a scheduled template send with variables that is canceled, one that goes out with a failed message whose SMTP error names the recipient, and one canceled at dispatch, the logs, problem bodies, `core.outbox_events`, `core.events`, `core.audit_events`, `core.jobs` and `core.idempotency_keys` hold no recipient address, no unsubscribe token, no SMTP password and no variable value; events and audit rows hold no body (template events name changed fields only).
- **AC-20**: The console's Email page has five tabs: **Send**, **Templates**, **Topics**, **Log** and **SMTP**. **Templates**: a table (key, name, subject, variables, updated), a "New template" dialog (key and name), and an editor page with name, description, subject, text and HTML, a sandboxed live preview (HTML and text) with an input per custom variable for sample values, Save, "Send test to me" and a confirmed delete. **Send**: "Write" or "Use a template" (a select; the template's custom variables become required inputs, and inline content's are found as you type), a live preview, "Send now" or "Schedule" (a date and time in the browser's time zone, named on screen, from now to 30 days ahead), a confirm naming the recipient estimate and the time, and Recent sends with the scheduled time, a confirmed Cancel on scheduled sends and "View log". **Log**: emails newest first (time, recipient, what: the auth kind or the send's subject, status, attempts, error), filters for status, source, user (search by email through `auth_user.list`, as the Send tab) and send (set by "View log" as `?send_id=`, clearable), and "Load more". The preview frame is spec 0017's (`sandbox=""`, the browser renderer that matches the server's). The schedule picker starts at least 2 minutes ahead and converts the local time with the browser's own date rules; the confirm says a topic's estimate may change by the send time. The editor asks before leaving with unsaved changes. A viewer sees everything read only, with no Save, Send, Cancel or Delete. Every tab works by keyboard and passes axe in light and dark.
- **AC-21**: `contract/` is regenerated (`contract export --check` passes, every new operation has a contract case), the SDKs are regenerated (`generate --check` passes; the server SDKs gain `template.*`, `email.cancelSend` and `email.listMessages`, and `email.send` takes `template`, `variables` and `sendAt`), `Orvano.Email` records the new instruments, the docs site gains *Email templates* and *Scheduling and the log* pages with compiled samples, and `deploy/smoke-test.sh` sends a template with a variable through Caddy and finds it rendered in Mailpit.

## Decision

**Chosen option**: Option 1: templates as their own table whose content a send copies when it is made; scheduling as a time on the same send row, run by the job queue's `RunAt`, with a dispatch step that checks the creator, the cancel state and the limit again; and the delivery log as the existing message list plus a per send twin, with addresses kept out of stored errors.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `mailpit-integration` (`Aaronontheweb/dotnet-skills`, `.claude/skills/mailpit-integration/`) · `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `react-hook-form` (`pproenca/dot-skills`, `.claude/skills/react-hook-form/`) · `zod` (`pproenca/dot-skills`, `.claude/skills/zod/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`)

Settled with the design spec and spec 0054 (the reasoning and runners up are in `rationale.md`):

- **Templates are the project's app email content**, apart from the four auth templates of spec 0017 (which stay on the Auth page). Addressed by key like topics, so code names `order-shipped`, not an ID.
- **A send copies its content.** What you previewed and scheduled is what goes out; a template edit never reaches a send already made, and deleting a template never breaks one.
- **SDK groups**: the `server` operations land in the generated `template` group (beside `topic`) and the `email` group (`cancelSend`, `listMessages`); `send_at` keeps its wire name in TypeScript (as every body field does) and is `sendAt` in Dart, and `variables` is the generator's free form map `EmailVariables` (`Record<string, unknown>` in TypeScript, `Map<String, Object?>` in Dart), since the contract exports it as a map schema; the server still refuses any value that is not a string (AC-7).
- **Variables are send wide.** One `variables` object per send, the same for every recipient; the only per recipient value is the built in `email` (Auth has no other user field to offer). Per recipient values are a follow up.
- **Values are text.** One pass, HTML encoded in HTML: no logic, no loops, no includes, so nothing in a value can run or expand.
- **Scheduling** is `send_at` on `email.sends`, at most 30 days ahead, cancel only (no reschedule: cancel and send again). The job queue runs on the injected `TimeProvider`, so tests move a `ManualClock` past `send_at`.
- **Acting later**: a send goes out only if its creator still may send when it is due. Revoking a key or removing (or demoting) a member stops its sends; a key that merely expires does not, so a rolled key or a function's short lived key keeps its schedule.
- **The limit counts when mail goes out** (`send_at`), checked when the send is made and again at dispatch when a topic grew.
- **The log** is `email.messages`, already recorded for 30 days: the console's Log tab, plus one `server` list per send without addresses.
- **Not here**: per recipient variables, reschedule, conditionals or loops in templates, template versions, CLI commands (feature 67), MCP tools (feature 76), templates in `orvano.json` (feature 66), open and click tracking, bounces.

Calls made here:

- **ID**: `tpl` (`EmailTemplateId`, kind "email template", owner Email).
- **Routes**: `server` at `/v1/templates` and `/v1/emails/{send_id}/cancel|messages`, `management` at `/v1/email/templates` and `/v1/email/sends/{send_id}/cancel`, following spec 0054's twins.
- **Errors**: three new codes, `email.template_exists` (409), `email.template_limit_reached` (409), `email.send_not_cancelable` (409); `email.template_not_found` (spec 0017) also covers a missing app template, and its description and hint are widened to say so.
- **Events**: `email_template.created`, `email_template.updated`, `email_template.deleted`, `email_send.canceled`.
- **Seam**: `IActorStanding` in `Orvano.Contracts`, implemented by Projects (which owns keys and members).

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Spec 0054, AC-10 and AC-11 | `subject` and `text` required; only the four built in variables | Exactly one of `template` and inline content; custom variables with values in `variables` (AC-5 to AC-7) |
| Spec 0054, AC-12 | The limit counts sends by `created_at` over the last 24 hours | Counts by `send_at`, 24 hours either side (AC-10), and again at dispatch (AC-11) |
| Spec 0054, AC-14 | The topic snapshot is at `created_at`; a topic send with an estimate of 0 is inserted already expanded, with no job | At `send_at` (AC-12); every send gets its job and the fan out starts with the dispatch check (AC-11) |
| Spec 0017, AC-11 subject rule | Line breaks in a value become spaces in the subject | Every control character and Unicode line or paragraph separator does (AC-8) |
| Spec 0054, AC-15 | A message gives up 24 hours after `created_at` | 24 hours after `send_at` |
| Spec 0054, AC-17 | Status `queued`, `sending`, `done` | Adds `scheduled` and `canceled`; the body adds `template`, `send_at`, `canceled_at` |
| Spec 0054, AC-25 | The trim removes sends older than retention by `created_at` | By `send_at` |
| Spec 0017, `email.template_not_found` | "The kind is not one of the four auth emails." | Also "the project has no template with this key" |
| Spec 0017, AC-15 list filters | `status`, `kind`, `send_id`, `source` | Adds `user_id` |
| Spec 0005, prefix registry | Lists the ID types | Adds `tpl` |
| Design spec, Messaging | "Send now or schedule"; templates with live preview and send test | Done here |
| Root `AGENTS.md`, Rules | Spec 0054's email lines | Adds this spec's scheduled send and template value lines, and the dispatch to the named exceptions. For `/sync` |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Email/AppTemplates/` | `AppTemplate` (key, name, description, content), `AppTemplateRules` (sizes, names, `variables`, `topic_only`), `AppTemplateStore`, `AppTemplateEndpoints` (server and management twins, the test) |
| `…/Sends/` | `SendVariables` (AC-7 rules and the merged values), `SendContent` takes custom names, `SendEndpoints` (template, variables, `send_at`, cancel twins, `email.list_messages`), `DailyLimit` by `send_at`, `SendDispatch` (AC-11), `ExpandSendJob` starts with the dispatch, `SendMessageJob` gives up from `send_at` and renders with variables |
| `…/Messages/` | `EmailMessageStore` and the list gain `user_id`; `RecipientRedaction` (AC-16) used where a send message's error is recorded |
| `…/AuthEmails/EmailCleanup.cs` | Forgets templates; trims sends by `send_at` |
| `server/src/Orvano.Contracts/IActorStanding.cs` | The seam |
| `server/src/Modules/Orvano.Modules.Projects/Standing/ActorStanding.cs` | The implementation: one read of the key or the membership |
| `server/src/Orvano.Wire/Ids/EmailTemplateId.cs`, `Events/EmailEvents.cs` | The ID and the four events |
| `server/tests/…` | The classes in *Critical test scenarios*, contract cases, matrix rows, `ProjectWallTests` for `email.templates`, the pinned lists |
| `console/src/email/` | `templates-tab.tsx`, `template-dialog.tsx`, `template-editor.tsx`, `templates.ts`, `log-tab.tsx`, `messages.ts`, `variables.ts`; `send-tab.tsx` and `recent-sends.tsx` gain templates, variables, schedule and cancel |
| `console/src/app/(console)/project/email/` | `templates/page.tsx`, `template/page.tsx` (`?key=`), `log/page.tsx`; `emailTabs` in `src/shell/nav.ts` |
| `contract/`, `sdks/*/generated/`, `examples/next` types | Regenerated |
| `website/src/content/docs/docs/email/` | `templates.mdx`, `scheduling.mdx`; samples `website/samples/typescript/send-template-email.ts` and `schedule-email.ts` |
| `deploy/smoke-test.sh` | The template send step |

### Data model

Schema `email`; the baseline `InitialEmail` is regenerated with the whole target (one baseline per schema until v1.0), carrying its hand written SQL across (the project wall policies, now also on `email.templates`, and the grants).

**`email.templates`** (new, project wall, index on `project_id` through the unique key):

| Column | Type | Null | Rule |
|---|---|---|---|
| `id` | `uuid` (`tpl`) | no | Primary key |
| `project_id` | `uuid` | no | Unique `(project_id, key)` |
| `key` | `text` | no | Check `^[a-z0-9][a-z0-9_-]{0,62}$` |
| `name` | `text` | no | 1 to 100 characters |
| `description` | `text` | yes | At most 500 characters |
| `subject` | `text` | no | 1 to 200 characters |
| `text` | `text` | no | 1 to 50,000 characters |
| `html` | `text` | yes | 1 to 100,000 characters |
| `created_at`, `updated_at` | `timestamptz` | no | |

**`email.sends`** (changed, spec 0054):

| Column | Change |
|---|---|
| `template_key` | New, `text`, null: the template's key when the send used one (no foreign key: a copy) |
| `variables` | New, `jsonb`, null: an object of string values, only the names the content uses; null when none (values hold no NUL, which `jsonb` refuses) |
| `send_at` | New, `timestamptz`, not null: when it goes out (`created_at` for a send now). Index `(project_id, send_at)` replaces `(project_id, created_at)` for the limit and the trim |
| `dispatched_at` | New, `timestamptz`, null: when the dispatch check passed |
| `canceled_at` | New, `timestamptz`, null; check `NOT (dispatched_at IS NOT NULL AND canceled_at IS NOT NULL)` |
| `created_by_type` | New, `text`, not null, check `IN ('api_key', 'account')`: the creator's actor type |
| `created_by_id` | New, `uuid`, not null: the key or account ID |

**Relationships**: a project has 0 to `MaxPerProject` templates; a send names at most one template by key, as a copy. No other table changes.

**State transitions**: a send is `scheduled` (not dispatched, not canceled, `send_at` ahead) → `queued` (due, not yet dispatched, or dispatched and fanning out) → `sending` → `done`; `scheduled` or `queued` before dispatch → `canceled` (caller, or the dispatch check). Only `dispatched_at` and `canceled_at` are stored; the status is derived (spec 0054). A template has no states.

### Contracts seam

```csharp
namespace Orvano.Contracts;

/// <summary>
/// Whether a caller may still do what it did earlier (spec 0056): a scheduled send checks its creator when it is due.
/// Implemented by the Projects module, which owns keys and members. Reads on its own connection.
/// </summary>
public interface IActorStanding
{
    /// <summary>
    /// For an <see cref="ActorType.ApiKey"/>: the key exists in <paramref name="project"/>, is not revoked and holds
    /// <paramref name="scope"/> (expiry is ignored). For an <see cref="ActorType.Account"/>: the account is a member of
    /// the project's organization with <paramref name="minimumRole"/> or higher. Any other actor: false.
    /// </summary>
    Task<bool> StillMayAsync(ProjectId project, ActorType type, Guid id, string scope, string minimumRole, CancellationToken cancellationToken);
}
```

### Flows

Every change reads `TimeProvider` once, runs in one Npgsql transaction under the project wall (`EmailSql.UseProjectAsync`) and commits through `ChangeCommitter`, as spec 0054.

**Template create**: validate (AC-1, AC-2); lock `orvano.email.templates:{project}`; count (refuse at the limit); insert (a unique violation answers `409`); write `email_template.created`; commit. **Update**: read `FOR UPDATE`; compare; when changed, update and write `email_template.updated` with `changed`. **Delete**: delete; write `email_template.deleted`. **Test**: read the template, `EffectiveSmtp`, `IAccountDirectory.GetAsync(caller)`; render with `SendVariables.ForTest`; send through `SmtpSender` (the private host guard applies to project settings); a dry run stops before the send.

**Create a send** (spec 0054's flow, changed):
1. Validate: the target, the content source (AC-5), `variables` (AC-7) against the content's custom names (inline: now; template: after the read in step 3, still answering `400`), `send_at` (AC-9). For an agent that is not a dry run, `403`.
2. Outside a transaction: the recipients' check for `user_ids`, the SMTP check, as spec 0054.
3. Transaction: lock `orvano.email.sends:{project}`; read the template (`404`) and copy its content, check its variables and `topic_only`; read the topic and count; `SendStore.WindowAsync(project, send_at)` (`send_at` and `estimated` of the sends not canceled with `send_at` in `(send_at − 24h, send_at + 24h)`, oldest first); `DailyLimit.Refusal` (AC-10: for each start `s` among those sends' times in `(send_at − 24h, send_at]` and `send_at` itself, the sum of the sends in `[s, s + 24h)` plus this estimate); a dry run answers here; insert with `send_at`, `template_key`, the used `variables`, `created_by_*` from `tenant.Actor` (an actor that is neither a key nor an account throws: a bug, never a silent send); write `email_send.created` (payload adds `template` and `send_at`); enqueue `email.expand_send` with `RunAt = send_at` and the send ID as dedupe key; commit.

**Dispatch** (`SendDispatch`, the first step of every `email.expand_send` run whose send has no `dispatched_at`):
1. Short read (after `HoldAsync`, which ends the job quietly for a project being deleted): the send. Gone, canceled or expanded: end. Already dispatched: go to the batches. `now < send_at`: throw `JobRetryException(send_at − now)`. `now > send_at + 24h`: cancel with reason `too_late` (step 3's cancel).
2. `IActorStanding.StillMayAsync(project, created_by_type, created_by_id, "email.write", "developer")`, on Projects' own connection. It answers false for a key or account that no longer exists; a throw fails this attempt (retried). The time between this read and step 3 is accepted: a revocation in that window is treated as after the dispatch.
3. Transaction: lock `orvano.email.sends:{project}`, then the send `FOR UPDATE` (cancel takes only the row lock and never the advisory lock, so the two cannot deadlock); still not canceled, dispatched or expanded, else stop; when step 2 said no, cancel (`canceled_at`, `error`, `email_send.canceled` with actor `system`, reason `creator_lost_access`), commit, end. For a topic send, count `subscribed` rows with `updated_at <= send_at`; when larger than `estimated`, run `DailyLimit.Refusal` with the other sends' stored estimates and the new count; refused cancels with reason `limit_reached`. Else set `dispatched_at` and `estimated`; commit. Then spec 0054's batches.

The job's last attempt: when it fails before dispatch, a final transaction cancels the send (reason `dispatch_failed`, actor `system`, with its event); after dispatch, spec 0054's finish with `error` stays.

**Cancel**: lock the send `FOR UPDATE`; `404`; `200` unchanged when canceled; `409` when dispatched or expanded; set `canceled_at`, write `email_send.canceled` (reason `caller`); commit. The queued job finds it canceled and ends; its `core.jobs` row is left to the queue's own trim.

**Send message** (`email.send_message`): spec 0054's job (payload IDs only); the give up time is `send_at + 24h`; values are the built ins plus `send.variables`; a failed attempt's error passes through `RecipientRedaction.Apply(error, to_address)` before it is stored or logged, and log lines carry the exception's type, never the exception.

**Reads of sends**: the list, get and window queries select only the columns they answer (never `text`, `html` or `variables`); only the dispatch and the message job read the content.

### API surface

`server` operations carry `.RequiresScope(...)`; `management` ones a role mark and `.RequiresProject()`. Every list takes `PageRequest`.

| Operation | Method and path | Access | Success | Key errors |
|---|---|---|---|---|
| `template.list` | `GET /templates` | server, `email.read` | `Page<EmailTemplateSummary>` | |
| `template.create` | `POST /templates` | server, `email.write` | `201` template | `400`, `409` exists, `409` limit |
| `template.get` | `GET /templates/{key}` | server, `email.read` | template | `404` |
| `template.update` | `PATCH /templates/{key}` | server, `email.write` | template | `400`, `404` |
| `template.delete` | `DELETE /templates/{key}` | server, `email.write` | `204` | `404` |
| `email.cancel_send` | `POST /emails/{send_id}/cancel` | server, `email.write` | send | `404`, `409` not cancelable |
| `email.list_messages` | `GET /emails/{send_id}/messages` | server, `email.read` | `Page<EmailSendMessage>` | `404` |
| `email_template.list`, `create`, `get`, `update`, `delete` | `/email/templates…` | management, viewer / developer | as the twins | as the twins |
| `email_template.test` | `POST /email/templates/{key}/test` | management, developer | as `auth_template.test` | `404`, `409` smtp, `502` |
| `email_send.cancel` | `POST /email/sends/{send_id}/cancel` | management, developer | send | `404`, `409` |
| `email.send`, `email_send.create` (changed) | as spec 0054 | as spec 0054 | send | plus `404` template |
| `email.list_sends`, `email.get_send`, `email_send.list`, `email_send.get` (changed) | as spec 0054 | as spec 0054 | send with the new fields | |
| `email_message.list` (changed) | `GET /email/messages` | management, viewer | adds `user_id` filter | |

That is 7 `server` and 7 `management` new operations: 14; five change.

**Bodies**: template (AC-1); template summary (AC-3: no `text`, no `html`); send (spec 0054 plus `template`, `send_at`, `canceled_at`; never `variables` or content); send message (AC-15).

### Error codes

| Code | Status | Title | Hint |
|---|---|---|---|
| `email.template_exists` | 409 | That template key is taken | Pick another key, or update the existing template |
| `email.template_limit_reached` | 409 | Too many templates | Delete a template you no longer use, or raise `Email:Templates:MaxPerProject` |
| `email.send_not_cancelable` | 409 | The send already went out | Only a send that has not started can be canceled |
| `email.template_not_found` (widened) | 404 | No such email template | List the project's templates, or for an auth email use verification, magic_link, passcode or password_reset |

### Events

Payloads in `Orvano.Wire/Events/EmailEvents.cs`; each writes its audit row with the same action and time. None holds an address, a body, a variable value, a token or a password.

| Event | Payload | Audit target and diff |
|---|---|---|
| `email_template.created`, `email_template.updated`, `email_template.deleted` | `project_id`, `template_id`, `key` (`changed`: field names, for an update) | `email_template`, the template's ID; `{key, name, description, subject}` before and after (text and HTML only as names in `changed`) |
| `email_send.canceled` | `project_id`, `send_id`, `reason` (`caller`, `creator_lost_access`, `limit_reached`, `too_late`, `dispatch_failed`) | `email_send`, the send's ID; `{status}` `scheduled` or `queued` to `canceled`, plus `reason` |
| `email_send.created` (changed) | adds `template` (key or null) and `send_at` | `after` adds `template` and `send_at` |

The actor is the key or the member; for a dispatch cancel, the system.

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Template | `variables`, `topic_only` | Derived from the stored subject, text and HTML with `TemplateRules.Placeholder()` at read time, never stored |
| Send with template | subject, text, HTML | The template row read inside the send's transaction, copied |
| Send | `variables` stored | The request's `variables`, filtered to the names the content uses |
| Send | `send_at` | The request, else `TimeProvider` now |
| Send | `created_by_type`, `created_by_id` | `ITenantContext.Actor` at creation |
| Send | `status` | `canceled_at` set: `canceled`; no `dispatched_at` and `send_at > now`: `scheduled`; then spec 0054's derivation |
| Limit | the window | Sum of `estimated` of the project's sends not canceled with `send_at` within 24 hours of this one's |
| Dispatch | standing | `IActorStanding.StillMayAsync` with `email.write` and `developer` |
| Dispatch | the new estimate | `count(*)` of the topic's `subscribed` rows with `updated_at <= send_at` |
| Message | values | Spec 0054's built ins plus `send.variables` |
| Message | give up time | `send.send_at + 24h` |
| Message | stored error | The SMTP failure text through `RecipientRedaction` |
| Test send | `to`, built ins | `IAccountDirectory.GetAsync(caller).Email`; the project's name, `Sample topic`, the sample unsubscribe link |
| Console schedule | time zone | `Intl.DateTimeFormat().resolvedOptions().timeZone` in the browser; sent as UTC |
| Log | `to`, status, error | `email.messages` (spec 0017), filtered by the request |
| Server message list | items | `email.messages` of the send, without `to_address` |
| Trim | the cut off | `now - Email:Messages:Retention` against `send_at` |

### Key invariants

- No send goes out after its creator lost the right to send it (checked at dispatch); no canceled send makes a message row.
- A send's content never changes after it is made; a template change reaches only later sends.
- A value is never interpreted: one pass, encoded for HTML, line breaks out of the subject.
- A project's sends in any 24 hour window `[t, t + 24h)` of `send_at` sum to at most the limit, counted by estimate when made and again when a topic grew at dispatch.
- Every send ends: dispatched and fanned out, or canceled with a reason; none stays `queued` after its job's last attempt.
- No address in any stored send message error, event, audit row, job, log line or server message list.
- No transaction spans two modules: Projects is read through the seam on its own connection.

### Security model

- **Who may do what**: keys with `email.read` or `email.write` read or change templates and read or cancel sends of their project; members read (viewer) and change, test, send and cancel (developer). Agents reach the `server` twins by scope: templates and cancel allowed, a real send refused.
- **Template rendering (untrusted data)**: senders are trusted, but variable values often carry end user input (a name, an order note). The renderer has no logic, so a value cannot run anything; values are HTML encoded (including quotes) and never parsed again; NUL characters are refused; sizes are capped. A value placed in an `href` is still the sender's responsibility (the docs say to put only links the backend builds there).
- **Acting later**: the creator is recorded on the send and checked when it is due; revoking a key or removing or demoting a member stops its unsent sends. The check runs in the job, so it holds even when nobody looks at the send; a failed check is never a yes, and a job that cannot dispatch cancels. A revocation in the moment between the check and the dispatch's commit counts as after the dispatch.
- **Log contents**: addresses only in `email.messages.to_address` (spec 0017: walled, trimmed, shown to members); stored send errors redacted; the server list answers user IDs only; bodies are never in the log, events or audit; variables live only on the send row and leave with it, never in a response (so never in `core.idempotency_keys`, which keeps a request hash and the response), a job payload, an event or an audit row.
- **Template authors**: the docs say a value in an `href` must be a link the backend built (HTML encoding does not stop a `javascript:` or `data:` link; mail clients block scripts, so the risk is a phishing link), and that a value inside `<style>` or a `style` attribute is not safe.
- **Abuse**: the daily limit now covers the future, the topic recount stops a schedule made against an empty topic from passing the limit later, 30 days ahead at most, the template cap.

### Configuration required

No new environment variable for self hosters. `EmailOptions`, validated at startup:

- `Templates:MaxPerProject`: default `200`, 1 to 1,000.

Constants: 30 days ahead, 50 variables, 10,000 characters a value, 100,000 characters in all, 40 characters a name, 50 custom names a template.

### Observability

- New `orvano.email.send_cancellations` (counter, tagged `reason`); `orvano.email.recipients` gains the tag `scheduled` (`true` or `false`).
- Logs: `Information` for a send dispatched (send ID, project, estimate) and a send canceled (send ID, project, reason), a template change (template ID, project); no address, body, value or token in any line.

### Docs site

- `/docs/email/templates/`: templates and their twins, the variables (built in and custom, names, sizes), one pass rendering and HTML encoding, the live preview and test, sending with a template and the copy rule. Sample `send-template-email.ts`: a Node script with `ORVANO_API_KEY` that creates the `order-shipped` template if missing and sends it to one user with `order_id`.
- `/docs/email/scheduling/`: `send_at`, the 30 days, cancel, the creator check (revoke stops, expiry does not), the limit by send time, the log in the console and `email.list_messages`. Sample `schedule-email.ts`: schedules a topic send for the next day at 09:00 UTC, prints its status, and cancels it when run with `--cancel`.

### Critical test scenarios

- Templates (`EmailTemplateTests`): create, list, get, update, delete on both twins; key, size and name rules; 51 custom names; taken key; the cap under concurrency; `variables` and `topic_only`; events and audit rows, verifies **AC-1** to **AC-3**
- Template test (`EmailTemplateTests`, Mailpit): arrives at the caller's address with sample values and `[name]`; project SMTP used; dry run sends nothing, verifies **AC-4**
- Template sends (`TemplateSendTests`, Mailpit): a template send with variables arrives rendered; edit and delete after the send change nothing; missing, built in, oversized and NUL values; `topic_only` in a user send; both content sources; a value with `{{email}}` and `"><script>` arrives literally and encoded, verifies **AC-5** to **AC-8**
- Scheduling (`ScheduledSendTests`, `PipelineTestHost` and a `ManualClock`): `send_at` bounds; status `scheduled` then `done`; the job runs only when due; the topic snapshot at `send_at`; cancel before, after (409) and twice; the limit by `send_at` both sides and its details; a topic that grew past the limit cancels at dispatch; give up from `send_at`, verifies **AC-9**, **AC-10**, **AC-12**, **AC-13**
- Acting later (`ScheduledSendTests`): a revoked key, a removed member and a demoted member cancel at dispatch with the event; an expired key and a rolled key still send; a send now with a revoked key cancels too; agents cancel but cannot send, verifies **AC-11**, **AC-13**
- Log (`EmailLogTests`): `user_id` filter; `email.list_messages` without addresses; an SMTP error naming the address in any case is stored redacted, verifies **AC-14** to **AC-16**
- Access (`RoleMatrixTests`, `ScopeCoverageTests`, contract cases, `EmailTemplateTests`), verifies **AC-17**
- Cleanup and leaks (`EmailCleanupTests`, `ProjectWallTests`, `EmailLeakTests`), verifies **AC-18**, **AC-19**
- Console (Playwright and axe, route mocks): the five tabs for a developer and a viewer; template dialog, editor, preview with variables, test, delete; compose with a template and variables, schedule and its confirm, cancel; the log with each filter and Load more, verifies **AC-20**
- SDKs, docs, contract and smoke (`ReaderTests` counts, the docs build, `generate --check`, the smoke step), verifies **AC-21**

### Handed to later specs

| Feature | What it must settle, and what this spec already fixed for it |
|---|---|
| 55 Function runtimes | A function's key that only expires keeps its scheduled sends; if functions get their own actor type, `IActorStanding` must answer for it (else their sends cancel at dispatch) |
| 66 Config as code | Templates in `orvano.json`, by key |
| 67 Full CLI command set | `orvano email templates`, `--send-at` and `cancel` |
| 76 MCP full tool set | Template tools; sends stay dry run only for agents |

## Build plan

Tracer Bullet: step 1 runs one thin thread from a template made with a server key, through a send with a variable, to a rendered message in Mailpit; each later step thickens one strand.

1. The thread: regenerate `InitialEmail` with `email.templates` and the new `email.sends` columns; `EmailTemplateId`; `AppTemplateRules` and `AppTemplateStore`; `template.create` and `template.get`; `email.send` with `template` and `variables` (users only); `SendVariables`; rendering with variables; `created_by_*` and `send_at` recorded as now; the Mailpit test, satisfies **AC-1**, **AC-2**, **AC-5** to **AC-8**
2. Templates complete: the rest of the twins, update and delete rules, events and audit, the cap, the widened `email.template_not_found`, the test send, satisfies **AC-1** to **AC-4**
3. Scheduling: `send_at` rules and `RunAt`, status derivation, `DailyLimit` by `send_at`, the topic snapshot and give up from `send_at`, cancel twins and `email_send.canceled`, the trim by `send_at`, satisfies **AC-9**, **AC-10**, **AC-12**, **AC-13**, **AC-18**
4. Acting later: `IActorStanding` and Projects' implementation, `SendDispatch` in the fan out with the topic recount, satisfies **AC-11**
5. Log: the `user_id` filter, `email.list_messages`, `RecipientRedaction`, satisfies **AC-14** to **AC-16**
6. Console: Templates tab, dialog and editor page; Send tab with templates, variables, schedule and confirm; Recent sends with cancel and View log; Log tab, satisfies **AC-20**
7. Close: cleanup, leak test, metrics, access matrix, contract and SDK regeneration, docs and samples, smoke step, pinned lists, satisfies **AC-17**, **AC-18**, **AC-19**, **AC-21**

## Consequences

**Positive**:
- Backends send named templates with their own values, and the console gives a real compose, preview and test loop.
- Scheduled mail goes out on time and stops when the access behind it is taken away.
- Support can find any email by user or send, with the SMTP error, and a backend can act on failed recipients.
- Everything reuses spec 0054's fan out, jobs and records; one new table.

**Negative / tradeoffs**:
- Variables are the same for every recipient of a send; personalizing beyond `email` means one send per user (up to the limit).
- The creator check means a scheduled send by a member who leaves does not go out, even if the team wanted it; someone must schedule it again.
- The limit counts estimates, not messages sent: skipped users and a topic that shrank still use room.
- A copied content means fixing a typo in a template does not fix sends already scheduled; cancel and send again.
- No reschedule; no logic in templates.

**Neutral**:
- 14 new operations, five changed, four events, three new error codes, one ID prefix, one seam.
- A send now also goes through the dispatch check, so a key revoked within the second after a send cancels it.

## Follow-up

- [ ] Per recipient variables for sends to `user_ids`, if developers ask.
- [ ] Reschedule (`PATCH send_at`) before dispatch.
- [ ] Cancel a revoked key's or a removed member's scheduled sends right away through events, so the console shows it before they are due.
