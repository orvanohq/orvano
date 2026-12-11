# 0056. Rationale: email templates, scheduling and log

## Context

Spec 0054 let trusted callers send email to users and topics, but every send carries its whole subject, text and HTML, goes out at once, and can use only four variables. The design spec promises more for Messaging: "HTML + text with `{{variables}}`, live preview and send test", "Send now or schedule", and a console Email area with "Templates with preview, topics, compose and schedule, delivery log". Scope row 65 adds that a failed send shows the SMTP error.

Three forces shape this. First, variable values are where untrusted data enters email: a backend fills `{{name}}` with whatever a user typed at sign up, so the renderer must never let a value become markup or a new template. Second, a scheduled send acts later on behalf of a caller whose access may be gone by then: a revoked key or a removed member must not keep mailing a project's users. Third, the delivery log is where personal data sits (addresses, SMTP errors that often echo them), so it must show enough to support a user and leak nothing to logs, events, audit rows or callers that should only see IDs.

The platform already gives much of what is needed: the job queue runs a job at a set time (`EnqueueOptions.RunAt`), spec 0017 records every message with its status and error for 30 days, spec 0054's fan out batches recipients, and the console has a sandboxed preview and a browser renderer identical to the server's. Keys and members belong to the Projects module, which Email may not read directly.

Not deciding leaves the design spec's Messaging line unmet and makes every app carry its email HTML in code; worse, a scheduling feature built without the creator check would quietly let a revoked key keep working.

## Options considered

### Option 1: copied templates, a time on the send, a dispatch check (chosen)

Templates are rows of their own. A send that names one copies its content in when it is made. Scheduling is a `send_at` column on `email.sends`; the existing fan out job is queued with `RunAt = send_at` and starts with a dispatch step that checks the cancel state, the creator's standing (through a new read only seam to Projects) and, for a topic that grew, the daily limit. The log is the existing message list plus one `server` twin per send.

**Pros**:
- One table and a few columns; reuses the job queue's timing, spec 0054's fan out and spec 0017's records.
- What was previewed is what goes out; deleting a template never breaks a scheduled send.
- The creator check runs in the job, the one place that always runs, so no path skips it.

**Cons**:
- A template fix does not reach sends already scheduled.
- Every send carries a copy of its content (up to about 150 KB) until the trim.
- The creator check needs a new seam into Projects.

### Option 2: live templates (render the latest template at send time)

A send stores only the template key and variables; each message reads the current template.

**Pros**:
- A typo fixed in the template fixes every queued and scheduled email.
- No copied content in `email.sends`.

**Cons**:
- A template edit midway through a fan out sends two versions to one audience.
- Deleting or breaking a template (for example adding a variable) fails sends that were valid when made, at a time nobody watches.
- The preview and the dry run no longer promise what goes out.

### Option 3: a separate scheduled sends table and a scheduler loop

Scheduled sends live in `email.scheduled_sends`; a minute scheduler (spec 0008's scheduler) moves due ones into `email.sends`.

**Pros**:
- `email.sends` keeps only real sends; the list of scheduled ones is its own query.

**Cons**:
- Two tables for one thing, a copy step that can fail between them, and the limit must count both.
- A minute of lag, where `RunAt` is exact.
- Cancel and status logic in two places.

### Creator standing, considered on its own

- **No check**: the send runs with whatever was true when it was made. Simplest, but a revoked key (often revoked because it leaked) keeps mailing users for up to 30 days. Rejected.
- **Cancel through events** (`api_key.revoked`, `member.removed`, `member.role_changed`): the console shows the cancel at once, but a consumer that lags or misses a case lets the send through, and every future way of losing access needs a new consumer. Kept as a follow up for display only.
- **Check at dispatch** (chosen): one question, asked at the only moment it matters, answered by the module that owns the truth. Expiry is ignored on purpose: rolling a key or a function's short lived key ending is normal life, not a withdrawal of consent.

### Variables, considered on their own

- **Send wide variables** (chosen): one object per send. Covers transactional mail (one user per send) and newsletters (the same values for all).
- **Per recipient variables** (`recipients: [{user_id, variables}]`): personalizes a 500 user send in one call, but stores values per message row, multiplies the leak surface and the request size. Left as a follow up.
- **A logic language** (Liquid, Handlebars, Scriban): loops and conditionals, but a real template engine is an execution surface for untrusted values and a second syntax beside spec 0017's. Rejected for v1.

## Rationale

Option 1 fits each force. The renderer stays spec 0017's one pass replace, so a value can never become a template or markup: the safety comes from having no logic to abuse, not from filtering. Copying content makes the send the unit of truth: the dry run, the confirm dialog and the message all describe the same thing, and a scheduled send is never broken by a later edit. Running the creator check inside the fan out job means the check cannot be skipped by any path that makes a send, including sends now, and it asks Projects (which owns keys and members) through a seam, so no transaction spans two modules.

Counting the limit by `send_at` keeps spec 0054's promise ("at most N recipients in any 24 hours") true when sends can be in the future; the 24 hours either side is stricter than an exact sliding check but simple to explain and to prove. The topic recount at dispatch closes the one hole scheduling opens: scheduling against an empty topic and filling it later.

The log needed almost nothing new: spec 0017 already records status, attempts and the SMTP error. Redacting the address out of stored errors is the one change that makes the error safe to show to a `server` caller and to log, and it costs one string replace.

## References

**Project sources**:
- Design spec, Messaging and console Email lines; scope row 65 and `docs/scope/email.md`.
- Spec 0017 (renderer, records, template test), spec 0054 (sends, topics, limit, fan out), spec 0008 (job queue `RunAt`), spec 0013 (scopes), spec 0011 (roles), spec 0033 (agents).

**Practices & standards**:
- Logic less templates for untrusted values; output encoding per context (OWASP).
- Authorization checked at the time of the action, not only at the time of the request, for deferred work.
- RFC 3339 times; UTC on the wire, the viewer's zone only in the console.
