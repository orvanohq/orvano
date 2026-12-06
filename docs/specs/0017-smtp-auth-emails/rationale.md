# 0017. SMTP and auth emails: rationale

The decision record for [index.md](index.md). `/develop` builds from the index; this file says why.

## Context

Every passwordless or password based sign in in Orvano ends in an email: a verification link after sign up, a password reset link, a magic link, a one time passcode (features 20 and 23). None of them can be built until the instance can send mail. The design spec settles the big lines: email goes over SMTP only, one SMTP configuration per instance (a per project override comes later, feature 64), setup offers a "send test email" button, and the four auth emails are built in templates that can be edited in the console. Feature 19's done line adds one more: a failed send must show the SMTP error.

Several forces pull on how this is built. The SMTP password is a credential and must go through spec 0009's envelope encryption, like every stored secret. A sign in link or a passcode is as good as the user's password while it lives, so it must not sit in plain text in the job queue, the logs or a delivery record. The project's rules forbid one transaction spanning two modules and require an outbox event and an audit row for every state change, while spec 0016 keeps end user email addresses out of the append only audit log. SMTP servers are slow and fail in many ways (refused connections, wrong passwords, missing TLS, greylisting with `4xx` replies, refused recipients with `5xx`), and an app user waiting for a passcode should not wait on them, nor learn from timing whether an account exists. And the admin who sets SMTP up, and the developer whose user "never got the email", both need the server's own words to fix it.

Two earlier specs handed feature 19 work beyond the scope row: spec 0010 suggested password reset by email for console accounts, and spec 0011 expected invite links to be emailed, which needs a canonical public URL setting because a background job has no request `Host` to trust. Neither is in the four auth emails the scope names.

Leaving this undecided blocks features 20, 23 and every later sign in method, and each would otherwise invent its own sending path.

## Options considered

### Option 1: An Email module that owns SMTP, templates and sending, behind a queued Contracts seam (chosen)

A new `Orvano.Modules.Email` with its own schema holds the instance SMTP setting, the projects' template edits and a record of each auth email. Auth calls `IAuthEmails.QueueAsync` inside its own transaction; the seam enqueues a job (the link or code sealed with spec 0009) and touches no `email` table. The job renders, sends through MailKit, records the outcome and retries until the link or code expires.

**Pros**:
- The module boundary matches the design spec (Email is one of the ten modules) and lets features 64 and 65 grow in place.
- The email is sent only if the sign in change commits, without a transaction spanning modules.
- Requests stay fast and constant time whatever SMTP does; temporary failures retry.
- Failures are recorded with the SMTP error for the console.

**Cons**:
- More moving parts: a module, a schema, a job, a record table.
- At least once: a crash at the wrong moment sends a second copy.
- The record appears only once the job runs, not at request time.

### Option 2: Send inside the request, from the Auth module

Auth owns the SMTP settings and templates and sends synchronously while handling sign up or a magic link request, answering an error when SMTP fails.

**Pros**:
- Fewest parts: no job, no record table, no new module.
- The caller learns of a failure immediately.

**Cons**:
- Every sign in request waits on SMTP (often seconds), and a timing difference can reveal whether an account exists.
- No retries: a greylisting `4xx` loses the email.
- An SMTP error would reach app users, or be swallowed.
- Puts instance settings and email templates into the Auth module, against the design spec's module list, and leaves features 64 and 65 to move them.

### Option 3: Event driven, Auth writes an outbox event and the Email module reacts

Auth writes an event such as `user.verification_requested` with the link; an Email consumer queues the send.

**Pros**:
- The purest module decoupling: Auth knows nothing of email.
- Reuses the outbox and consumer machinery as is.

**Cons**:
- Events are the public record: they are delivered to webhooks and realtime later and kept in the event log, so a link or code in a payload leaks a credential. Sealing it inside an event makes the event useless to everyone else.
- The audit row every event needs would record a sign in attempt per email, filling the audit log.

## Rationale

Option 1 is the only one that meets all the forces at once. The job queue already commits with the caller's transaction (spec 0008), so the seam gives "send only if the sign in change commits" without a transaction spanning two modules, which neither Option 2 (no queue) nor Option 3 (a public event) gives cleanly. The link and code are credentials; Option 3 would put them in the event log, Option 1 seals them with the data key spec 0009 already gives every project. Sending in a job keeps sign in requests fast and their timing independent of whether an email went out, which matters for account enumeration; Option 2 cannot. And a record per email is what lets the console show the SMTP error of a failed auth email, which the done line asks for.

The engineer chose the parts that are product calls: queue rather than send inline; record each auth email for 30 days on the project's Auth page rather than keep only the last failure; edit templates per project with defaults in code; show the project's name as the sender; MailKit; records as a named exception to the outbox rule; the test button tests saved settings; Mailpit for local mail. The named exception follows the precedent of the session touch and the sign in throttle: these rows are an operational log, not domain state, and putting them through events would push end user addresses toward the audit log, which spec 0016 forbids.

The console account emails go to a new feature because they are a different audience (instance accounts, not app users), need a public URL setting no auth email needs, and include a password reset flow for admins that deserves its own Beta design. They reuse this spec's sender unchanged.

**Calls made in writing, with the runner up:**

- **Own renderer, not Scriban**: a fixed variable list per kind is all an auth email needs, and validation can then prove every stored template renders. Runner up: Scriban, already a dependency of the SDK generator; its loops and functions widen what a template may do without a use.
- **Browser preview**: instant as you type, no extra endpoint; the rules are three lines (match, encode in HTML, flatten the subject). Runner up: a server preview endpoint, one renderer but a request per keystroke pause.
- **Synchronous test sends**: the error must come back in the answer. Runner up: queue the test and poll.
- **A connection per email**: auth volume is small; pooling adds stale connection handling. Runner up: a pooled client per settings version.
- **Always check certificates**: a skipped check silently sends credentials to whoever answers. Runner up: a "skip certificate check" option (a follow up if self hosters ask).
- **Retry plan to the link's expiry**: past `expires_at` the email is useless. Runner up: the job queue's default backoff.
- **Seal only `link` and `code`**: the recipient address is already in event payloads elsewhere (spec 0016); sealing it would hide nothing new and complicate the list. Runner up: seal the whole payload.
- **Settings in the database, not environment variables**: the console changes them without a restart, and the test button proves exactly what is saved. Runner up: `Email:Smtp:*` settings, which the install script would write; feature 93 calls the API instead.
- **`security` `none` refuses credentials**: a password over clear text is sniffable. Runner up: allow it with a warning.
- **Trim project by project**: `auth.user_sessions.trim` already deletes across projects by looping over them under each wall, so no `SECURITY DEFINER` function and no grant is needed. Runner up: a definer function, which widens what the app login can reach.
- **The template test goes only to the caller's own address**: any developer may save any HTML, so a free `to` would let them mail it from the instance's domain to anyone. Runner up: a free `to` with a named rate limit.
- **Credentials as a pair**: a username without a password, or the reverse, is almost always a typing mistake; requiring both or neither keeps "authenticate when a username is saved" exact. Runner up: authenticate with an empty password.
- **Only a refused recipient or message is permanent**: a `5xx` to `MAIL FROM` (such as `530` authentication required) is an instance setting an admin can fix, like a wrong password, so it retries. Runner up: every `5xx` is permanent.
- **No revocation check**: revocation lists are often unreachable from a server, which would fail every send; the chain and host name are still checked. Runner up: MailKit's default, checking revocation.
- **`Email:Smtp:Timeout` below the idempotency claim lock**: a test send longer than the lock lets a repeated request take the claim over and send twice. Runner up: a two minute ceiling.
