# 0054. Email sending and topics: trusted callers send to users and topics, users manage their own subscriptions, every topic email carries a one click unsubscribe, and a project can bring its own SMTP

**Date**: 2026-12-11
**Status**: Accepted

> Amended 2026-12-13 by [spec 0070](../0070-full-cli-command-set/index.md): the handoff row 67 is done. `orvano email send` and `orvano email topics ...` are generated from the contract.

> Amended 2026-12-14 by [spec 0075](../0075-config-as-code/index.md): handoff row 66 is done: topics are in `orvano.json` (`email.topics`, by key); a topic delete needs `--confirm topic:<key>`.

## Summary

This spec lets an app send its own email. A backend with a server key, a function (which runs with a short lived server key) or a developer in the console sends one message to a list of the project's users or to a topic, such as `news`, that users subscribe to. App users never send: they can only list the topics they may join, subscribe and unsubscribe, from the SDKs. Every topic email gets an unsubscribe link and the one click unsubscribe headers mail providers ask for, and a user who unsubscribes stays unsubscribed until they choose to come back. A project can also save its own SMTP settings, which then send both its app emails and its auth emails. For building, this means three new tables and a widened `email.messages` in the `email` schema, two new IDs, a send that fans out in a background job, a small seam to read users' addresses from Auth, 30 operations, an Email page in the console with Send, Topics and SMTP tabs, and an unsubscribe page.

## Requirements

**User stories**:
- As a backend developer, I want to send an email to some of my users or to everyone subscribed to a topic with one call and a server key, so that my app can tell people about orders, news and changes.
- As a developer in the console, I want to send the same email from a form, so that I can reach my users without writing code.
- As an app user, I want to see which topics I can join and subscribe or unsubscribe from inside the app, so that I get only the email I want.
- As someone who got a topic email, I want one click to stop that topic, and I want it to stay stopped, so that I am never mailed again because the app's backend added me back.
- As a project owner, I want my project's email to go through my own SMTP server and address, so that my app sends from my domain and my volume never touches the instance's reputation.
- As an instance admin, I want each project's sending capped per day, and agents kept from mailing real users, so that one project or one runaway agent cannot spam through the instance.

**Acceptance criteria** (the contract, each one checkable on its own):

*Topics*

- **AC-1**: `POST /v1/topics` (`topic.create`, `server`, scope `email.write`) and its console twin `POST /v1/email/topics` (`email_topic.create`, developer) take `key` (required, `^[a-z0-9][a-z0-9_-]{0,62}$`), `name` (required, 1 to 100 characters, no control characters), `description` (optional, at most 500 characters, no control characters except line breaks) and `self_service` (optional, default `true`), and answer `201` with the topic and `Location`. A topic answers `id` (`tpc_`), `key`, `name`, `description`, `self_service`, `subscriber_count` (rows in state `subscribed`), `created_at` and `updated_at`. A taken key answers `409` `email.topic_exists`; a project with `Email:Topics:MaxPerProject` topics (default 100) answers `409` `email.topic_limit_reached` (creates take a per project advisory lock before counting). It writes `email_topic.created` and its audit row.
- **AC-2**: `GET /v1/topics` and `GET /v1/email/topics` (`topic.list`, `email_topic.list`; `email.read`, viewer) page topics by `key` then `id`; `GET .../{topic}` (`topic.get`, `email_topic.get`) answers one topic by its key, or `404` `email.topic_not_found`. `PATCH .../{topic}` (`topic.update`, `email_topic.update`; `email.write`, developer) changes `name`, `description` (`null` clears it) and `self_service`; the key never changes. An empty `PATCH` answers `400`; a `PATCH` that changes nothing answers `200` with no event; a change writes `email_topic.updated`. `DELETE .../{topic}` (`topic.delete`, `email_topic.delete`) removes the topic and every subscription row it had (subscribed and opted out, so the users' opt outs of that key are forgotten: a new topic with the same key starts empty), answers `204`, and writes `email_topic.deleted`; queued topic emails of a deleted topic end `skipped` (AC-16). `subscriber_count` comes from one grouped count per page, never one query per topic.

*Subscriptions and consent*

- **AC-3**: A subscription row is `(topic, user)` in one of two states: `subscribed`, or `opted_out` (the user said no). A user with no row is not subscribed. Every change records `changed_by`: `user` (the user's own call), `link` (the unsubscribe link), `server` (a key) or `console` (a member).
- **AC-4**: `GET /v1/email/subscriptions` (`email_subscription.list`, `client`, `.RequiresNoScope()`, a signed in user only) answers the topics the user may see, by `key`: every `self_service` topic, plus any other topic where the user has a row. Each item has `topic` (key), `name`, `description` and `subscribed` (`true` only in state `subscribed`). Any caller that is not a signed in user (a key, an agent, a guest) answers `403` `auth.forbidden` ("Only a signed in user may call this."); no credential answers `401`.
- **AC-5**: `POST /v1/email/subscriptions` (`email_subscription.subscribe`, user only) with `topic` (a key) subscribes the caller: no row or `opted_out` becomes `subscribed` (`changed_by: user`) and writes `topic_subscription.subscribed`; already `subscribed` writes nothing. Both answer `200` with the item (a subscription has no URL of its own, so no `201` and no `Location`). A topic that does not exist, or one that is not `self_service`, answers `404` `email.topic_not_found` (the user cannot tell them apart).
- **AC-6**: `DELETE /v1/email/subscriptions/{topic}` (`email_subscription.unsubscribe`, user only) sets the caller's row to `opted_out` (`changed_by: user`), making a row when there was none, answers `204` and writes `topic_subscription.opted_out`. Already `opted_out` answers `204` and writes nothing. It works on every `self_service` topic and on every other topic the user has a row on, so a user can always leave a topic they were put on; any other topic, unknown or one the user cannot see, answers `404` `email.topic_not_found`, as AC-5 does (2027-01-01). The unsubscribe link (AC-19) works for every topic, whether or not a row exists.
- **AC-7**: `POST /v1/topics/{topic}/subscribers` (`topic.add_subscriber`, `email.write`) with `user_id` subscribes that user (`changed_by: server`): no row becomes `subscribed` and writes `topic_subscription.subscribed`; already `subscribed` writes nothing; both answer `200` with the subscriber. `opted_out` answers `409` `email.subscriber_opted_out` and changes nothing, so only the user can undo their own opt out. A user that is not one of the project's users answers `422` `email.recipient_not_found`. A user with no email address may be subscribed (their topic emails are skipped until they have one). The console has no add (a member cannot subscribe someone else either).
- **AC-8**: `DELETE /v1/topics/{topic}/subscribers/{user_id}` (`topic.remove_subscriber`, `email.write`) and `DELETE /v1/email/topics/{topic}/subscribers/{user_id}` (`email_topic.remove_subscriber`, developer) delete a `subscribed` row, answer `204` and write `topic_subscription.removed`. An `opted_out` row is kept (the user's no stays on record) and no row at all answers `204` with nothing written.
- **AC-9**: `GET /v1/topics/{topic}/subscribers` and `GET /v1/email/topics/{topic}/subscribers` (`topic.list_subscribers`, `email_topic.list_subscribers`; `email.read`, viewer) page a topic's rows by `user_id`, with an optional `state` filter. A subscriber answers `user_id`, `state`, `changed_by`, `created_at` and `updated_at`; the console twin also answers `email` (the user's current address from Auth, or `null`), so a member can see who is on a topic. The `server` body has no `email`: a backend that wants addresses reads its users (`user.get`).

*Sending*

- **AC-10**: `POST /v1/emails` (`email.send`, `server`, `email.write`) and `POST /v1/email/sends` (`email_send.create`, developer) take exactly one of `user_ids` (1 to 500 distinct `usr_` IDs; a repeated ID answers `400`) or `topic` (a key), plus `subject` (required, 1 to 200 characters, no line break), `text` (required, 1 to 50,000 characters), `html` (optional, 1 to 100,000 characters) and `reply_to` (optional, spec 0010's email rule). Both or neither of `user_ids` and `topic` answer `400` `request.validation_failed`. They answer `201` with the send and `Location`. A send answers `id` (`snd_`), `topic` (key or `null`), `user_ids` (or `null`), `subject`, `status` (`queued`, `sending` or `done`), `error` (`null`, or why the fan out stopped), `recipients` (`estimated`, `queued`, `sent`, `failed`, `skipped`), `created_at` and `updated_at`. It writes `email_send.created` and its audit row, and queues the fan out in the same transaction. A `server` operation acts in the key's own project (a function's short lived key is scoped to its project the same way), so it needs no `Orvano-Project` header. A send to `user_ids` is transactional mail: it ignores topics and opt outs, and the sender is responsible for only mailing what their users expect.
- **AC-11**: The text, HTML and subject may use only these `{{ name }}` variables (spec 0017's syntax): `app_name` and `email` in every send, and `topic_name` and `unsubscribe_url` in a topic send. Any other name, or a topic only name in a user send, answers `400` `request.validation_failed` on its field naming the variable.
- **AC-12**: A send is refused before anything is written when: a `user_ids` entry is not one of the project's users (`422` `email.recipient_not_found`, naming every missing ID), the topic does not exist (`404` `email.topic_not_found`), neither the project nor the instance has SMTP settings (`409` `email.smtp_not_configured`), or the project's recipients in the last 24 hours plus this send's estimate would pass `Email:Sending:DailyRecipientLimit` (default 10,000; `429` `email.send_limit_reached`). The estimate is the number of `user_ids`, or the topic's `subscribed` rows at request time; skipped recipients still count. The `429` `detail` names the limit and the time room frees up: walk the counted sends oldest first, dropping each one's estimate, and name the first one's `created_at + 24h` after which the rest plus this send fit; a send whose estimate alone passes the limit says "This send is larger than the daily limit." with no time. The check and the insert hold a per project advisory lock, so two sends cannot both squeeze under the limit. A topic send with an estimate of 0 is allowed: it answers `201` and ends `done` with no messages.
- **AC-13**: An agent token (spec 0033) holding `email.write` may call `email.send`, `topic.add_subscriber` and `topic.delete` only as a dry run; a real call answers `403` `agent.approval_required` ("A person or a server key must do this, since it mails or forgets real users."). A dry run of either send runs every check of AC-10 to AC-12 and answers the dry run envelope with the send that would be made, writing and queuing nothing.
- **AC-14**: The fan out (`email.expand_send` job) makes one `email.messages` row (`kind: send`, `queued`, with `send_id`, `topic_id`, `user_id` and `to_address`, the user's address at fan out time) and one `email.send_message` job per recipient, in batches of 500 users by `user_id`. Each batch reads the next IDs after `expanded_through` in a short read, asks Auth for their addresses, then in one transaction locks the send, reads the same ID range again, inserts the rows and jobs for users in both reads and moves `expanded_through` to the batch's last ID, so a rerun continues and never makes a second row for one `(send, user)` (a unique index backs this). The recipients are: for `user_ids`, those users; for a topic, the users whose row is `subscribed` with `updated_at` at or before the send's `created_at` (so a user who subscribed or came back later is not included; both times come from the server's `TimeProvider`, so a clock step between processes can move the edge by that much). A user who has no email address, is blocked or no longer exists gets no row and counts in `skipped`. One job run handles every batch (no yields; `Timeout` 30 minutes, `MaxAttempts` 20); a run that fails on its last attempt marks the send expanded with `error` set, so it never stays `queued` forever. A clean stop during that attempt is not a failure: the runner gives the try back and the next start goes on (2027-01-01).
- **AC-15**: Each message is sent like an auth email (spec 0017, AC-13 and AC-14): rendered with `app_name` (the project's name), `email` (the recipient), and for a topic `topic_name` and `unsubscribe_url`; from `"<from_name or project name>" <from_address>` of the project's SMTP settings, else the instance's; with `Reply-To` when given; `Message-ID` `<eml_…@domain>`, the same on every retry; retried on the same plan, until `Email:Send:MaxAttempts` or 24 hours after the send was made. Any error while building the message (not while talking to the server) ends it `failed` at once. A message arrives in Mailpit with its subject, both parts (or only the text part when there is no `html`) and the right `From`. At most 4 send messages run at once on each process (the job's fixed `MaxConcurrency`), so a large send never starves auth emails of workers.
- **AC-16**: Just before a topic message's SMTP conversation the job checks the user's row again: a row that is no longer `subscribed`, or a topic that is gone, ends the message `skipped` with the reason ("The user unsubscribed before it was sent." or "The topic was deleted before it was sent.") and sends nothing. An opt out that lands during that conversation may still see one message (delivery is at least once, as spec 0017).
- **AC-17**: `GET /v1/emails` and `GET /v1/email/sends` (`email.list_sends`, `email_send.list`; `email.read`, viewer) page the project's sends newest first; `GET .../{send_id}` (`email.get_send`, `email_send.get`) answers one send with its counts from its message rows, or `404` `email.send_not_found`. `status` is `queued` until the fan out finishes, then `sending` while any message is `queued`, then `done`; `recipients.skipped` is the send's `skipped` column plus its `skipped` messages. `email_message.list` (spec 0017) gains `send_id` in each item and the optional filters `send_id` and `source` (`auth`: the four auth kinds; `send`: tenant sends); the console's Auth emails list asks for `source=auth`.

*Unsubscribe*

- **AC-18**: Every topic message carries `List-Unsubscribe: <{public url}/v1/email/unsubscribe?token={token}>` and `List-Unsubscribe-Post: List-Unsubscribe=One-Click` (RFC 8058), and `unsubscribe_url` is `{public url}/console/unsubscribe/#token={token}` (a fragment, so the browser never sends the token to the server, its logs or a `Referer`). A topic send whose text or HTML lacks `{{unsubscribe_url}}` gets a footer added to that part: "You get this email because you subscribed to {{topic_name}}. Unsubscribe: {{unsubscribe_url}}" (a link in HTML). The token binds the project, the topic and the user with a keyed hash (`IKeyedHash`, HMAC SHA 256, purpose `email.unsubscribe`); it holds no address and never expires. A master key rotation voids every link already mailed (accepted: users can still leave in the app, and the page then says the link no longer works).
- **AC-19**: `GET /v1/email/unsubscribe?token=` (`email_unsubscribe.get`, `client`, anonymous) answers `project_name`, `topic_name` and `subscribed`. `POST /v1/email/unsubscribe?token=` (`email_unsubscribe.confirm`, anonymous) accepts an empty body, a JSON object or the form `List-Unsubscribe=One-Click`, sets the row `opted_out` (`changed_by: link`, the actor the user), writes `topic_subscription.opted_out` and answers `200` with the same body and `subscribed: false`; already `opted_out` answers the same with nothing written; with `Orvano-Dry-Run` it answers the same body and writes nothing. A token that does not verify, or whose project, topic or user is gone, answers `404` `email.unsubscribe_link_invalid`. The token is verified before any database read, both operations use the anonymous rate limit tier, and the token never appears in a log line (it rides in the query, which the request telemetry redacts, and a problem's `instance` is the path without the query, as spec 0043's signed links). A `GET` never changes anything, so link scanners cannot unsubscribe anyone.
- **AC-20**: `/console/unsubscribe/#token=…` (an entry page, no sign in) shows the project and topic names and an "Unsubscribe" button that posts the token, then "You're unsubscribed from <topic>." A link that does not work shows "This unsubscribe link no longer works. You won't get more email from it." It works by keyboard and passes axe in light and dark.

*Project SMTP*

- **AC-21**: `GET`, `PATCH` and `DELETE /v1/email/project_smtp` and `POST /v1/email/project_smtp/test` (`project_smtp_settings.get`, `update`, `delete`, `test`; get viewer, the rest admin; `management`, `.RequiresProject()`) behave exactly as spec 0017's AC-1 to AC-5 for the instance settings, on one row per project: same fields, same rules (and one more: `security: none` answers `400` on `security` with the code `encryption_required`, unless `Email:Smtp:AllowPrivateHosts` is `true`; 2027-01-01), same answers, the password sealed with `ISecretProtector` under the project's scope (purpose `email.project_smtp.password`, context `smtp`), events `project_smtp_settings.updated` and `project_smtp_settings.deleted`. The test sends only to the caller's own account email (as spec 0017's template test), so `to` is not a field. Because a project's host is chosen by a project member, every connection made with project settings (test, auth emails, sends) resolves the host first and refuses loopback, private, link local, unique local, shared (CGNAT), unspecified and multicast addresses (`502` `email.send_failed`, "The SMTP host resolves to a private address."), unless `Email:Smtp:AllowPrivateHosts` is `true` (the AppHost and the tests set it); it then connects to the address it checked, so a DNS answer that changes in between cannot reach a private one. Instance settings are the admin's and are not checked. Project settings saved with `none` before 2027-01-01 keep sending, so an upgrade stops no sign in email; their next change must name `starttls` or `tls`.
- **AC-22**: Wherever a project's email is sent (auth emails, tenant sends, the auth template test) the project's settings are used when they exist, else the instance's; there is no fallback from a failing project setting to the instance. Each attempt of a queued message reads the settings again, so a change applies to retries. `IAuthEmails.IsConfiguredAsync` takes the project and answers whether either exists, so saving project settings turns on the auth email flows (sign up verification, password reset, passwordless) for that project alone; `auth_template.list`'s `smtp_configured` means the same. Instance account emails (spec 0024) and the instance SMTP test keep using the instance settings only.

*Everything*

- **AC-23**: Clients cannot send: a user token or guest on `email.send`, `topic.*` or any `/v1/email/...` `management` operation gets `403` `auth.forbidden` (or `401` with no credential), and no `client` operation sends email (the unsubscribe flow sends none). A key without the scope gets `403` `auth.scope_required`. Every `management` operation carries its role mark and `.RequiresProject()` and none carries `.AllowsAgents` (agents use the `server` twins); `RoleCoverageTests`, `ScopeCoverageTests` and the role matrix pass.
- **AC-24**: Every `POST`, `PATCH` and `DELETE` honors `Idempotency-Key` and `Orvano-Dry-Run`, except `email_unsubscribe.confirm`, which accepts and ignores the key (`.IgnoresIdempotencyKey()`; repeating it is harmless, and storing the key would tie a stranger's request to the token).
- **AC-25**: When `project.deleted` arrives the project's topics, subscriptions, sends, messages and project SMTP settings are removed; when `user.deleted` arrives that user's subscription rows go too. The daily trim removes `email.sends` rows older than `Email:Messages:Retention` with their messages; until then a send keeps its subject and bodies, so the console can show them. Recording, updating and trimming these rows, and the fan out's progress, write no event (named exceptions).
- **AC-26**: With the app's logs at `Debug` (the ASP.NET Core request logs stay at `Warning`, as spec 0043), across a project SMTP save and test, a user send, a topic send with an unsubscribe and a failed message, the logs, problem bodies, `core.outbox_events`, `core.events`, `core.audit_events`, `core.jobs` and `core.idempotency_keys` hold no SMTP password, no unsubscribe token and no recipient address; events and audit rows name users by ID only.
- **AC-27**: The console's Email page (`/console/project/email/`) replaces the stub with three tabs. **Send**: choose "Users" (pick users by searching email through `auth_user.list`, up to 500) or "Topic" (a select), subject, text, optional HTML with the sandboxed preview of spec 0017, the variables shown for the choice, Send (asks first, naming the recipient estimate), then the send's status, and a Recent sends list with counts. **Topics**: the topic table (key, name, self service, subscribers), create and edit dialogs, a confirmed delete, and a topic's subscribers with remove. **SMTP**: the project settings form with test and remove, and a line saying whether the instance's settings are used instead. A viewer sees everything read only. Every tab works by keyboard and passes axe in light and dark.
- **AC-28**: The SDKs expose the user's subscriptions: TypeScript `orvano.emailSubscription.list()`, `subscribe({ topic })`, `unsubscribe(topic)` and Dart the same, and the server SDKs `email.send`, `email.getSend`, `email.listSends` and `topic.*`. `contract/` is regenerated (`contract export --check` passes, every new operation has a contract case), the SDKs are regenerated (`generate --check` passes), `Orvano.Email` records the new instruments, the docs site gains *Sending email* and *Email topics* pages with compiled samples, and `deploy/smoke-test.sh` sends a topic email through Caddy and finds it in Mailpit with its `List-Unsubscribe` header.

## Decision

**Chosen option**: Option 1: a send record that fans out in a background job into spec 0017's per message rows and send jobs, with topics and opt outs as Email tables, addresses read from Auth through a new read only seam, and a project SMTP row that every project send prefers.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `mailpit-integration` (`Aaronontheweb/dotnet-skills`, `.claude/skills/mailpit-integration/`) · `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `react-hook-form` (`pproenca/dot-skills`, `.claude/skills/react-hook-form/`) · `zod` (`pproenca/dot-skills`, `.claude/skills/zod/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`)

Settled with the design spec and the earlier specs (the reasoning and runners up are in `rationale.md`):

- **Who sends**: server keys (`email.send`, `server`, `email.write`), functions through their short lived server key (spec 0053 gives it; nothing here is function specific), and console members with developer or admin (`email_send.create`). App users and guests never reach a send. Agents may dry run a send, a subscriber add or a topic delete, never do one.
- **Recipients**: only the project's users, by ID, or a topic. No raw addresses, so a leaked key cannot mail strangers and every recipient is someone who signed up to the app.
- **Consent**: opt in. No row means not subscribed; a user's own "no" (in the app or by link) is a row the backend and the console cannot overwrite; only the user can subscribe again.
- **Self service topics**: a topic is `self_service` by default; a topic that is not (such as `beta-testers`) is hidden from users who are not on it and only a key adds people, but anyone on it can always leave.
- **Unsubscribe**: a keyed hash token with no expiry, one click by `POST` on the API (RFC 8058) and a human page in the console's entry pages; `GET` never unsubscribes. The footer is added unless the sender placed `{{unsubscribe_url}}` themselves.
- **Fan out**: a send row, then the `email.expand_send` job, then one `email.messages` row and one `email.send_message` job per recipient, reusing spec 0017's sender, builder, failure classes and retry plan. Topic recipients are a snapshot at the send's time, checked again right before each message.
- **Abuse limits**: `Email:Sending:DailyRecipientLimit` per project over a rolling 24 hours (default 10,000), at most 500 users per send, at most `Email:Topics:MaxPerProject` topics, the normal API rate limits on top. Agents cannot send for real.
- **Project SMTP**: a full second settings row per project (no field by field merge), changed by admins only, preferred for every project email including auth emails; no silent fallback; its host may not resolve to a private address unless the instance allows it.
- **Content**: subject, text (required) and optional HTML with a fixed variable list; reusable templates, per recipient variables and scheduling are feature 65.
- **Not here**: CLI commands (feature 67), MCP tools for sending (feature 76; agents call the REST API), templates, scheduling and the delivery log page (feature 65), bounce tracking (deferred).

Calls made here:

- **IDs**: `tpc` (`EmailTopicId`, kind "email topic", owner Email) and `snd` (`EmailSendId`, kind "email send", owner Email). Messages keep `eml`.
- **Routes**: the twins follow spec 0041's pattern: `server` at `/v1/emails` and `/v1/topics`, `management` at `/v1/email/sends` and `/v1/email/topics`, `client` at `/v1/email/subscriptions` and `/v1/email/unsubscribe`. Topics are addressed by key, like buckets by name.
- **Addresses from Auth**: a new read only seam, `IEndUserDirectory.FindRecipientsAsync(project, userIds)`, implemented by Auth, read on its own connection before the Email transaction (no transaction spans two modules). Email stores user IDs, never addresses, except the `to_address` spec 0017 already records per message.
- **Unsubscribe endpoints name the project in the token**: the second exception, after `file.serve`, to "a project endpoint carries `.RequiresProject()`"; they carry `.AllowAnonymous()` and no `.RequiresProject()`, and run under the token's project wall.
- **Errors**: eight new codes: `email.topic_not_found` (404), `email.topic_exists` (409), `email.topic_limit_reached` (409), `email.subscriber_opted_out` (409), `email.recipient_not_found` (422), `email.send_not_found` (404), `email.send_limit_reached` (429), `email.unsubscribe_link_invalid` (404).
- **Events**: `email_topic.created`, `email_topic.updated`, `email_topic.deleted`, `topic_subscription.subscribed`, `topic_subscription.opted_out`, `topic_subscription.removed`, `email_send.created`, `project_smtp_settings.updated`, `project_smtp_settings.deleted`.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Spec 0017, AC-15 and `email.messages` | Four auth kinds; statuses `queued`, `sent`, `failed` | Adds kind `send`, status `skipped`, columns `send_id` and `topic_id`, and the list filters `send_id` and `source` (AC-17) |
| Spec 0017, AC-13 and *Contracts seam* | Auth emails use the instance settings; `IsConfiguredAsync()` takes no project | The project's settings first (AC-22); `IsConfiguredAsync(project)` |
| Spec 0017, AC-16 named exception | Recording, updating and trimming `email.messages` rows | Also the fan out's rows and `email.sends` progress, the trim of `email.sends`, and deleting a user's subscription rows on `user.deleted` (AC-25) |
| Spec 0017, *Handed to later specs*, 64 | The per project SMTP override; sends to users, lists and topics | Done here |
| Spec 0013, scope table | `email.read`, `email.write` reserved | Used by `email.*` and `topic.*` |
| Spec 0012, `.RequiresProject()` rule | One exception, `file.serve` | Second exception: the two unsubscribe operations (`.AllowAnonymous()`, the project from the token) |
| Spec 0005, prefix registry | Lists the ID types | Adds `tpc` and `snd` |
| Root `AGENTS.md`, Rules | Named outbox exceptions; idempotency exceptions; `.RequiresProject()` exceptions | Adds this spec's lines. For `/sync` |
| Design spec, Messaging | "Send now or schedule" | Send now here; schedule is feature 65 |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Email/Topics/` | `Topic` (aggregate: key, name, description, self service), `TopicKey`, `TopicStore`, `TopicEndpoints` (server and management twins), `SubscriptionStore` (the consent rules of AC-3 to AC-8), `SubscriberEndpoints`, `SubscriptionEndpoints` (client) |
| `…/Sends/` | `SendRequest` rules, `SendVariables`, `SendStore`, `SendEndpoints` (twins), `SendLimit` (the daily check), `ExpandSendJob`, `SendMessageJob`, `UnsubscribeFooter` |
| `…/Unsubscribe/` | `UnsubscribeToken` (make and verify with `IKeyedHash`), `UnsubscribeEndpoints` |
| `…/Smtp/` | `ProjectSmtpSettingsEndpoints`, `ProjectSmtpSettingsStore`, `EffectiveSmtp` (project row else instance row, and the scope to open its password with); `SmtpSettingsReader` opens either scope |
| `…/AuthEmails/`, `…/Templates/`, `…/Messages/` | The auth job and template test use `EffectiveSmtp`; `MessageBuilder` takes optional `Reply-To`, list headers and a text only body; `EmailMessageStore` and the list gain `send_id`, `topic_id`, `skipped` and the filters; `EmailCleanup` also forgets topics, sends and project SMTP, deletes a deleted user's subscriptions, and trims sends |
| `server/src/Orvano.Contracts/IEndUserDirectory.cs` | `IEndUserDirectory`, `EndUserRecipient` |
| `server/src/Orvano.Contracts/IAuthEmails.cs` | `IsConfiguredAsync(ProjectId, CancellationToken)` |
| `server/src/Modules/Orvano.Modules.Auth/Users/EndUserDirectory.cs` | The implementation, one query under the project wall; the five `IsConfiguredAsync` callers pass the project |
| `server/src/Orvano.Wire/Ids/EmailTopicId.cs`, `EmailSendId.cs` | The two IDs |
| `server/src/Orvano.Wire/Events/EmailEvents.cs` | The nine events |
| `server/tests/…` | The classes in *Critical test scenarios*, contract cases, role and scope matrix rows, `ProjectWallTests` for the new tables, the pinned lists (`SchedulerTests`, `EventConsumerTests`, `ReaderTests`, `ContractCatalogTests`) |
| `console/src/email/` | `email-page.tsx`, `send-tab.tsx`, `recent-sends.tsx`, `topics-tab.tsx`, `topic-dialog.tsx`, `subscribers-sheet.tsx`, `project-smtp-tab.tsx`, `sends.ts`, `topics.ts`, `project-smtp.ts`; reuses `render.ts` and the preview frame from `src/auth-email/` |
| `console/src/app/(console)/project/email/` | `page.tsx` (Send), `topics/page.tsx`, `smtp/page.tsx`; `emailTabs` in `src/shell/nav.ts` |
| `console/src/app/(entry)/unsubscribe/` | The unsubscribe page |
| `contract/`, `sdks/*/generated/`, `examples/next` types | Regenerated |
| `website/src/content/docs/docs/email/` | `sending.mdx`, `topics.mdx`; samples `website/samples/typescript/send-topic-email.ts` and `website/samples/dart/email_topics.dart` |
| `deploy/smoke-test.sh` | The topic send step |

### Data model

Schema `email`; the baseline `InitialEmail` is regenerated with the whole target below (one baseline per schema until v1.0), carrying its hand written SQL across. Every new table has `project_id`, the project wall (`EnableProjectWall`) and an index on `project_id`.

**`email.topics`** (new):

| Column | Type | Null | Rule |
|---|---|---|---|
| `id` | `uuid` (`tpc`) | no | Primary key |
| `project_id` | `uuid` | no | Unique `(project_id, key)` |
| `key` | `text` | no | Check `^[a-z0-9][a-z0-9_-]{0,62}$` |
| `name` | `text` | no | 1 to 100 characters |
| `description` | `text` | yes | At most 500 characters |
| `self_service` | `boolean` | no | Default `true` |
| `created_at`, `updated_at` | `timestamptz` | no | |

**`email.topic_subscriptions`** (new):

| Column | Type | Null | Rule |
|---|---|---|---|
| `topic_id` | `uuid` | no | Primary key `(topic_id, user_id)`; foreign key to `email.topics (id)` `ON DELETE CASCADE` |
| `user_id` | `uuid` | no | The user by ID only; index `(project_id, user_id)` for the user's list and `user.deleted` |
| `project_id` | `uuid` | no | |
| `state` | `text` | no | Check `IN ('subscribed', 'opted_out')`; partial index `(topic_id, user_id) WHERE state = 'subscribed'` for the fan out and counts |
| `changed_by` | `text` | no | Check `IN ('user', 'link', 'server', 'console')` |
| `created_at`, `updated_at` | `timestamptz` | no | `updated_at` is when the state last changed |

**`email.sends`** (new):

| Column | Type | Null | Rule |
|---|---|---|---|
| `id` | `uuid` (`snd`) | no | Primary key |
| `project_id` | `uuid` | no | Index `(project_id, created_at DESC, id DESC)` for the list; index `(project_id, created_at)` for the limit |
| `topic_id` | `uuid` | yes | Foreign key `ON DELETE SET NULL`; set for a topic send |
| `topic_key` | `text` | yes | The key at send time, for display after a delete; check `(topic_key IS NULL) = (user_ids IS NOT NULL)` |
| `user_ids` | `uuid[]` | yes | 1 to 500 distinct IDs, sorted |
| `subject` | `text` | no | 1 to 200 characters |
| `text` | `text` | no | 1 to 50,000 characters |
| `html` | `text` | yes | 1 to 100,000 characters |
| `reply_to` | `text` | yes | |
| `estimated` | `integer` | no | The recipient estimate (AC-12), counted against the limit |
| `expanded` | `boolean` | no | Default `false`; `true` when the fan out finished |
| `expanded_through` | `uuid` | yes | The last user ID the fan out handled |
| `error` | `text` | yes | Why the fan out stopped early (its last attempt failed), else null |
| `skipped` | `integer` | no | Default 0: users with no address, blocked or gone at fan out time |
| `created_at`, `updated_at` | `timestamptz` | no | |

**`email.messages`** (changed, spec 0017):

| Column | Change |
|---|---|
| `kind` | Check adds `send` |
| `status` | Check adds `skipped` (final) |
| `send_id` | New, `uuid`, null; foreign key to `email.sends (id)` `ON DELETE CASCADE`; set exactly when `kind = 'send'` (check); unique `(send_id, user_id) WHERE send_id IS NOT NULL` |
| `topic_id` | New, `uuid`, null; no foreign key (the topic may go before the message ends) |

**`email.project_smtp_settings`** (new): `project_id` (primary key) and the same columns and checks as `email.smtp_settings` (spec 0017), with `password` sealed under the project's scope.

**Relationships**: a project has 0 to `MaxPerProject` topics; a topic has many subscription rows (one per user at most); a project has many sends; a send has 0 to many message rows; a project has 0 or 1 project SMTP row. Users are referenced by ID only.

**State transitions**: a subscription row is created `subscribed` (user, key) or `opted_out` (user, link); `subscribed` → `opted_out` (user, link); `opted_out` → `subscribed` (user only); `subscribed` → deleted (key, console). A send is `queued` (fan out not finished) → `sending` (some message `queued`) → `done` (none `queued`), derived from `expanded` and the message rows, never stored. A send message is `queued` → `sent` | `failed` | `skipped`.

### Contracts seam

```csharp
namespace Orvano.Contracts;

/// <summary>Reads the project's end users for email (spec 0054). Implemented by the Auth module.</summary>
public interface IEndUserDirectory
{
    /// <summary>
    /// The users among <paramref name="userIds"/> that exist in the project, in no particular order; an ID that is not a
    /// user of the project is left out. At most 500 IDs per call. Reads on its own connection under the project wall.
    /// </summary>
    Task<IReadOnlyList<EndUserRecipient>> FindRecipientsAsync(ProjectId project, IReadOnlyCollection<UserId> userIds, CancellationToken cancellationToken);
}

/// <summary>One user as email sees them. <paramref name="Email"/> is personal data: never log it.</summary>
public sealed record EndUserRecipient(UserId UserId, string? Email, bool Blocked);
```

`IAuthEmails.IsConfiguredAsync(ProjectId project, CancellationToken)` replaces the parameterless one; `IAccountEmails` keeps its own (instance only).

### Flows

Every change reads `TimeProvider` once for its rows, event and audit row, runs in one Npgsql transaction under the project wall (`EmailSql.UseProjectAsync`) and commits through `ChangeCommitter`. A change that writes no event marks the idempotency key committed itself.

**Create a topic**: validate; take `pg_advisory_xact_lock` on `('email.topics', project)`; count (refuse at the limit); insert (unique violation answers `409`); write `email_topic.created`; commit.

**Subscription changes** (subscribe, unsubscribe, add, remove, link): lock the topic row `FOR SHARE` (a delete waits); read the row `FOR UPDATE`; apply the AC-3 to AC-8 rules; when something changed, upsert or delete and write the event with `changed_by`; commit. A concurrent first insert by two callers is settled by `INSERT … ON CONFLICT (topic_id, user_id) DO NOTHING` and a reread. `add_subscriber` first asks `IEndUserDirectory` for the user (outside the transaction).

**Create a send** (`email.send`, `email_send.create`):
1. Validate the body (AC-10, AC-11). For an agent caller that is not a dry run, answer `403` (AC-13).
2. Outside any transaction: for `user_ids`, `FindRecipientsAsync` (missing IDs answer `422`); read whether settings exist (`EffectiveSmtp.ExistsAsync`, `409` otherwise).
3. Transaction: lock `('email.sends', project)`; for a topic, read the topic (`404`) and count its `subscribed` rows as the estimate; read `(created_at, estimated)` of the project's sends with `created_at > now - 24h`, oldest first; when their sum plus the estimate passes the limit answer `429` with the time of AC-12; a dry run answers here; insert the send; write `email_send.created`; enqueue `email.expand_send` (`ProjectId` set, dedupe key the send ID); commit; answer `201`. A topic send with an estimate of 0 is inserted already `expanded`, with no job.

**Fan out** (`email.expand_send`, `MaxAttempts` 20, `Timeout` 30 minutes, payload `send_id` and `project_id`): `HoldAsync` first (false ends the job). Then loop, one batch at a time:
1. Short read under the wall: the send (gone or `expanded`: end); the next 500 user IDs after `expanded_through`, from `user_ids` or from the topic's rows `WHERE state = 'subscribed' AND updated_at <= send.created_at`, ordered by `user_id`. None left: one transaction sets `expanded` and ends. A topic that is gone does the same.
2. `FindRecipientsAsync` for those IDs, on Auth's own connection.
3. One transaction under the wall: lock the send row; read the same ID range again (from `expanded_through` to the batch's last ID); for each ID in both reads, a user with an address who is not blocked gets a message row (`EmailId.New()`, `queued`, `to_address`, `created_at` now, `ON CONFLICT (send_id, user_id) DO NOTHING`) and an `email.send_message` job (ID only payload); the others add to `skipped`; set `expanded_through` to the batch's last ID; commit.

When the job's attempt is its last and it fails, a final transaction sets `expanded` and `error` ("The send could not be fanned out: …", without addresses), so the send ends `done` with what it has.

**Send a message** (`email.send_message`, payload `email_id`, `project_id`, `send_id` only; `MaxAttempts` 100, above `Email:Send:MaxAttempts`; `Timeout` 5 minutes; `MaxConcurrency` 4): spec 0017's three steps. Step A also reads the send (gone: end), the message row (final: end), the user's subscription for a topic (not `subscribed`, or no topic: `skipped` with its reason, end; AC-16), `EffectiveSmtp` (none: `failed` "SMTP is not configured for this project or instance."), and the age (`now > send.created_at + 24h`: `failed` "The email could not be sent within 24 hours." plus the last error). Step 2 opens the password with the scope `EffectiveSmtp` names, renders (`SendVariables`), adds the footer and headers for a topic, builds (any exception here is permanent: `failed`) and sends, connecting through the private host guard for project settings. Step B records like spec 0017, with the 24 hours in place of `expires_at`.

**Unsubscribe link** (`email_unsubscribe.confirm`): parse and verify the token before any database read (constant time compare; a bad one answers `404`); `IProjectDirectory.FindAsync` (gone: `404`); set the actor to the token's user (`Actor.User`) before any write; under the project's wall read the topic and `FindRecipientsAsync` the user (either gone: `404`); apply the unsubscribe rule with `changed_by: link` (a dry run stops before the write); answer.

**Project SMTP**: spec 0017's instance flows on the project's row, admin only for changes and the test, the lock key `('email.project_smtp', project)`, the password scope `SecretScope.ForProject(project)`; the test sends to `IAccountDirectory.GetAsync(caller).Email`. `EffectiveSmtp.ReadAsync(connection, transaction, project)` answers the project row with `(scope: project)` if it exists, else the instance row with `(scope: instance)`, else `null`; `SmtpSettingsReader.OpenAsync(settings, scope)` opens the password under that scope. The instance table has no wall, so it is readable inside a walled transaction. The private host guard (AC-21) sits in `SmtpSender`: for project settings it resolves the host, checks every address, opens a socket to the first allowed one and hands that socket to MailKit (`ConnectAsync(Socket, host, port, …)`), so TLS still checks the certificate against the host name.

### Rendering and the message

- `SendVariables` validates with `TemplateRenderer`'s pattern and the AC-11 list, and renders with spec 0017's rules (HTML encoded in `html`, line breaks dropped in `subject`).
- Values: `app_name` the project's name; `email` the recipient; `topic_name` the topic's name at send time; `unsubscribe_url` the console link of AC-18.
- Footer (topic sends): text `\n\n--\nYou get this email because you subscribed to {{topic_name}}.\nUnsubscribe: {{unsubscribe_url}}\n`; HTML a `<p>` with inline muted styles and an `<a href="{{unsubscribe_url}}">Unsubscribe</a>`, inserted before the last `</body>` (case insensitive) when there is one, else appended. Each part is checked on its own: a part that already holds `{{unsubscribe_url}}` (by the renderer's own placeholder pattern) gets no footer.
- Message: `MessageBuilder` gains `replyTo`, `listUnsubscribe` (adds both RFC 8058 headers) and a text only body when `html` is null. Topic messages also carry `List-Id: <topic key>.<project id>.<from domain>` so mail clients can group them. `Auto-Submitted: auto-generated` stays.
- Token: `base64url(project 16 bytes ‖ topic 16 ‖ user 16 ‖ HMAC 32)` with no padding, 107 characters; the HMAC is `IKeyedHash.Compute("email.unsubscribe", the 48 bytes)`. Verification checks the length, decodes, recomputes and compares with `CryptographicOperations.FixedTimeEquals`.

### API surface

`server` operations carry `.RequiresScope(...)`; `management` ones a role mark and `.RequiresProject()`; `client` ones `.RequiresNoScope()` (subscriptions) or `.AllowAnonymous()` (unsubscribe). Every list takes `PageRequest`.

| Operation | Method and path | Access | Success | Key errors |
|---|---|---|---|---|
| `email.send` | `POST /emails` | server, `email.write`; agents dry run only | `201` send | `400`, `403` agent, `404` topic, `409` smtp, `422` recipient, `429` |
| `email.list_sends` | `GET /emails` | server, `email.read` | `Page<EmailSend>` | |
| `email.get_send` | `GET /emails/{send_id}` | server, `email.read` | send | `404` `email.send_not_found` |
| `topic.list` | `GET /topics` | server, `email.read` | `Page<EmailTopic>` | |
| `topic.create` | `POST /topics` | server, `email.write` | `201` topic | `409` exists, `409` limit |
| `topic.get` | `GET /topics/{topic}` | server, `email.read` | topic | `404` |
| `topic.update` | `PATCH /topics/{topic}` | server, `email.write` | topic | `400`, `404` |
| `topic.delete` | `DELETE /topics/{topic}` | server, `email.write`; agents dry run only | `204` | `403` agent, `404` |
| `topic.list_subscribers` | `GET /topics/{topic}/subscribers` | server, `email.read` | `Page<TopicSubscriber>` | `404` |
| `topic.add_subscriber` | `POST /topics/{topic}/subscribers` | server, `email.write`; agents dry run only | `200` subscriber | `403` agent, `404`, `409` opted out, `422` |
| `topic.remove_subscriber` | `DELETE /topics/{topic}/subscribers/{user_id}` | server, `email.write` | `204` | `404` topic |
| `email_send.create`, `email_send.list`, `email_send.get` | `/email/sends…` | management, developer / viewer | as the server twins | as the twins, no agent case |
| `email_topic.create`, `list`, `get`, `update`, `delete`, `list_subscribers`, `remove_subscriber` | `/email/topics…` | management, developer for changes, viewer for reads | as the twins | as the twins |
| `email_subscription.list` | `GET /email/subscriptions` | client, user only | `Page<EmailSubscription>` | `403` |
| `email_subscription.subscribe` | `POST /email/subscriptions` | client, user only | `200` | `403`, `404` |
| `email_subscription.unsubscribe` | `DELETE /email/subscriptions/{topic}` | client, user only | `204` | `403`, `404` |
| `email_unsubscribe.get` | `GET /email/unsubscribe?token=` | client, anonymous | unsubscribe body | `404` `email.unsubscribe_link_invalid` |
| `email_unsubscribe.confirm` | `POST /email/unsubscribe?token=` | client, anonymous, ignores `Idempotency-Key` | unsubscribe body | `404` |
| `project_smtp_settings.get`, `update`, `delete`, `test` | `/email/project_smtp…` | management, viewer / admin | as spec 0017 | as spec 0017, plus the private host refusal |

That is 11 `server`, 10 `management` sends and topics, 4 project SMTP, 3 subscription and 2 unsubscribe operations: 30.

**Bodies**: send (AC-10), topic (AC-1), subscriber (AC-9), subscription item (AC-4), unsubscribe (`project_name`, `topic_name`, `subscribed`), project SMTP settings (spec 0017's settings body). `email_message.list` items gain `send_id`.

### Error codes

| Code | Status | Title | Hint |
|---|---|---|---|
| `email.topic_not_found` | 404 | No such email topic | List the project's topics, or create this one |
| `email.topic_exists` | 409 | That topic key is taken | Pick another key, or update the existing topic |
| `email.topic_limit_reached` | 409 | Too many topics | Delete a topic you no longer use, or raise `Email:Topics:MaxPerProject` |
| `email.subscriber_opted_out` | 409 | The user opted out of this topic | Only the user can subscribe again, from your app |
| `email.recipient_not_found` | 422 | Not a user of this project | Send only to IDs from this project's users |
| `email.send_not_found` | 404 | No such send | Sends are kept for `Email:Messages:Retention` |
| `email.send_limit_reached` | 429 | Daily sending limit reached | Wait until the time in the detail, or ask your admin to raise `Email:Sending:DailyRecipientLimit` |
| `email.unsubscribe_link_invalid` | 404 | This unsubscribe link does not work | The topic or the account may be gone; you get no more email from it |

### Events

Payloads in `Orvano.Wire/Events/EmailEvents.cs`; each writes its audit row with the same action and time. None holds an address, a body, a token or a password.

| Event | Payload | Audit target and diff |
|---|---|---|
| `email_topic.created`, `email_topic.updated`, `email_topic.deleted` | `project_id`, `topic_id`, `key` (`changed` for an update) | `email_topic`, ID the topic; `{key, name, description, self_service}` before and after |
| `topic_subscription.subscribed`, `topic_subscription.opted_out`, `topic_subscription.removed` | `project_id`, `topic_id`, `topic` (key), `user_id`, `changed_by` | `topic_subscription`, ID `<topic key>/<user id>`; `{state, changed_by}` before and after |
| `email_send.created` | `project_id`, `send_id`, `topic` or `user_count`, `estimated` | `email_send`, ID the send; `before` null, `after` `{topic, user_count, estimated, subject}` |
| `project_smtp_settings.updated`, `project_smtp_settings.deleted` | as spec 0017's instance events, plus `project_id` | `project_smtp_settings`, the project; as spec 0017 |

The actor is the key, the member, the user (their own calls and their link) or, for nothing here, the system.

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Topic | `subscriber_count` | `count(*)` of the topic's `subscribed` rows |
| Subscriptions list | which topics | `self_service` topics ∪ topics with a row for `IEndUserClaims.Current.UserId` |
| Subscriber | `email` | `IEndUserDirectory.FindRecipientsAsync` for the page's user IDs |
| Any user only call | the user | `IEndUserClaims.Current` (null: `403`) |
| `changed_by` | `user`, `link`, `server`, `console` | The operation that made the change |
| Send | `estimated` | `user_ids.Length`, or the topic's `subscribed` count in the create transaction |
| Send | the limit window | `sum(estimated)` of the project's sends with `created_at > now - 24h`; the time room frees is AC-12's walk |
| Send | `recipients.queued`, `sent`, `failed`, `skipped` | One grouped `count(*)` of the send's message rows by status; `skipped` adds the send's `skipped` column |
| Send | `status` | `expanded` false: `queued`; any message `queued`: `sending`; else `done` |
| Message | recipient address | `EndUserRecipient.Email` at fan out time, stored in `to_address` |
| Message | `From` | `EffectiveSmtp`'s `from_address`, name its `from_name` when the project row has one, else the project's name |
| Message | `app_name` | `IProjectDirectory.FindAsync(project).Name` at send time |
| Message | `topic_name` | The topic's `name` at send time (a rename applies) |
| Message | `unsubscribe_url`, `List-Unsubscribe` | `PublicUrl.Console("unsubscribe/#token=…")` and `PublicUrl.Origin + "/v1/email/unsubscribe?token=" + token` |
| Message | give up time | `send.created_at + 24h` |
| Message | `Message-ID` | `MessageBuilder.AuthMessageId(email id, from)` |
| Unsubscribe | `project_name`, `topic_name` | `IProjectDirectory.FindAsync`, the topic row |
| Project SMTP test | `to` | `IAccountDirectory.GetAsync(caller).Email` |
| Auth email | which settings | `EffectiveSmtp.ReadAsync(project)` in step A |
| Trim | the cut off | `now - Email:Messages:Retention` |

### Key invariants

- Only a server key, a console member (developer up) or a function's key creates a send; no `client` operation sends, and an agent's send is a dry run.
- Every recipient of a send is a user of the project; every recipient of a topic message was `subscribed` at the send's time and still was when the message was checked just before its SMTP conversation.
- An `opted_out` row changes only by the user's own subscribe; no key or member subscribes over it.
- A user who leaves a topic (in the app or by link) is sent no message of it whose check runs after that moment (at least once delivery may still finish one already past its check).
- Every topic message has the RFC 8058 headers and a working unsubscribe link in each part.
- A project's sends in any 24 hours sum to at most the limit, counted by estimate.
- No transaction spans two modules: Auth is read through the seam on its own connection; Email writes only `email` tables and `core.jobs`.

### Security model

- **Who may do what**: keys with `email.read` or `email.write` read or change topics, subscribers and sends of their project; members read (viewer) and change or send (developer); users manage only their own rows; anyone holding a token manages only that token's row. Project SMTP changes and its test are admin only: the host is a place the server connects to, so it is also guarded against private addresses (AC-21). Its `from_address` and name are the project's choice; an admin who sends as a domain they do not own is caught by the receiving side's SPF, DKIM and DMARC checks, not here (the docs say to set those up for the relay).
- **Agents**: reach the `server` twins by scope (spec 0033), but a real send, subscriber add or topic delete is refused (dry run only); other topic and subscriber changes are allowed within the issuer's role. No `management` operation here carries `.AllowsAgents`.
- **Consent**: opt in; a user's no is final for everyone but the user; non self service topics are invisible to users who are not on them; leaving is always possible.
- **Unsubscribe tokens**: unforgeable (HMAC under the master key), carry IDs only, never logged (the token rides in the query of the API link and the fragment of the page link; request logs stay at `Warning` and telemetry redacts query values, as spec 0043), verified before any database read, and only ever take the user off one topic.
- **Abuse**: the daily recipient limit, 500 users per send, the topic cap, recipients only from the project's users, the normal rate limits, and the agent rule. The admin may raise the limit; a project with its own SMTP is still counted, since the instance still does the work. There is no instance wide cap across projects in v1 (a follow up). Send messages run at most 4 at once per process, so auth emails keep their workers.
- **Personal data**: addresses live in Auth; Email keeps them only in `email.messages.to_address` (spec 0017: walled, trimmed, removed with the user or project) and briefly in memory. Subscriptions are personal data of the user and leave with them.
- **Content**: senders are trusted (keys and developers), so HTML is sent as given; the console preview stays sandboxed (spec 0017).

### Configuration required

No new environment variable for self hosters. `EmailOptions`, validated at startup:

- `Sending:DailyRecipientLimit`: default `10000`, 1 to 10,000,000.
- `Topics:MaxPerProject`: default `100`, 1 to 1,000.
- `Smtp:AllowPrivateHosts`: default `false`; `true` lets project SMTP settings reach private addresses and use `security: none` (the AppHost and the tests set it, for Mailpit).

Constants: 500 users per send and per fan out batch, the 24 hour give up time, the fan out's 30 minute run.

### Observability

- `orvano.email.sends` gains the kind `send` and the result `skipped`; new `orvano.email.recipients` (counter, tagged `target` `users` or `topic`) when a send is created; new `orvano.email.unsubscribes` (counter, tagged `changed_by`).
- Logs: `Information` for a send created (send ID, project, estimate), a fan out finished (send ID, queued, skipped), a topic change; `Warning` for a refused send by limit (project); no address, body or token in any line.

### Docs site

- `/docs/email/sending/`: who can send, recipients, variables, the footer and headers, the daily limit and how to raise it, project SMTP and the fallback rule (with SPF, DKIM and DMARC set up at the relay for the from domain), at least once delivery, retries and the 24 hours, reading a send's counts, what a function does (its server key). Sample `send-topic-email.ts`: a Node script with `ORVANO_API_KEY` that creates the `news` topic if missing, then sends to it and prints the send's counts.
- `/docs/email/topics/`: self service topics, consent rules (who can add, who can undo an opt out), the subscription calls in TypeScript and Dart, the unsubscribe link and page (and that a master key rotation voids links already mailed). Sample `email_topics.dart`: lists the signed in user's topics and toggles one.

### Critical test scenarios

- Topics (`EmailTopicTests`): create, list, get, update, delete on both twins; key rules, taken key, the cap under concurrency; delete removes rows; events and audit rows, verifies **AC-1**, **AC-2**
- Consent (`TopicSubscriptionTests`): each transition of AC-3 to AC-8 from each caller kind; opted out refuses add and survives remove; non self service hidden but leavable; a key, guest and agent on the user calls; `user.deleted` removes rows, verifies **AC-3** to **AC-9**, **AC-25**
- Sending (`EmailSendTests`, Mailpit): a user send arrives with `From`, both parts, `Reply-To`; text only; variables and unknown ones; every refusal of AC-12; the limit under two concurrent sends; agent real send refused and dry run allowed; dry run queues nothing, verifies **AC-10** to **AC-13**, **AC-15**
- Fan out (`EmailFanOutTests`, `PipelineTestHost`): 1,203 subscribers in three batches with a crash between batches and no second row; the snapshot excludes a later subscriber; blocked, address less and deleted users skipped; an opt out between fan out and send ends `skipped`; a deleted topic; counts and status; the 24 hour give up, verifies **AC-14**, **AC-16**, **AC-17**
- Unsubscribe (`UnsubscribeTests`, Mailpit): the headers and footer in both parts, a sender's own `{{unsubscribe_url}}` keeps the footer out; `GET` changes nothing; one click `POST` with the form body; tampered, truncated and other project tokens; gone topic and user; repeated confirm; then a server add refused, verifies **AC-18**, **AC-19**
- Project SMTP (`ProjectSmtpSettingsTests`, Mailpit): spec 0017's settings cases on the project row; an auth email and a send go through the project's Mailpit, another project through the instance's; a failing project setting does not fall back; `IsConfiguredAsync(project)`, verifies **AC-21**, **AC-22**
- Access (`RoleMatrixTests`, `ScopeCoverageTests`, contract cases, `EmailAccessTests`): users, guests and keys without scope on every operation, verifies **AC-23**, **AC-24**
- Cleanup and leaks (`EmailCleanupTests`, `ProjectWallTests`, `EmailLeakTests`), verifies **AC-25**, **AC-26**
- Console (Playwright and axe, route mocks): the three tabs for a developer and a viewer, the send confirm and status, topic dialogs and subscriber removal, project SMTP; the unsubscribe page states, verifies **AC-20**, **AC-27**
- SDKs, docs, contract and smoke (`ReaderTests` counts, the TS and Dart integration tests for subscriptions against the SDK test server, the docs build, `generate --check`, the smoke step), verifies **AC-28**

### Handed to later specs

| Feature | What it must settle, and what this spec already fixed for it |
|---|---|
| 54 Function sandbox | Nothing: a function sends with its short lived server key holding `email.write` |
| 65 Email templates, scheduling & log | Reusable templates with more variables may replace a send's inline content (the variable syntax and AC-11's names keep their meaning); scheduling sets a future time on `email.sends`; the delivery log page reads `email.messages` with `source` and `send_id`; the console Email page gains Templates, Log and compose with templates |
| 66 Config as code | Topics in `orvano.json` |
| 67 Full CLI command set | `orvano email send`, `orvano email topics` |
| 76 MCP full tool set | Tools for topics; a send tool stays dry run only for agents |
| Deferred, bounces | A provider API with bounce webhooks could mark addresses undeliverable |

## Build plan

Tracer Bullet: step 1 runs one thin thread from a server key's send through the fan out to a message in Mailpit; each later step thickens one strand.

1. The thread: regenerate `InitialEmail` with every table and column above; `EmailSendId`, `EmailTopicId`; `IEndUserDirectory` and Auth's implementation; `SendVariables`, `SendStore`, `email.send` and `email.get_send` (users only), `email.expand_send`, `email.send_message` reusing the sender; the counts and status; the Mailpit test, satisfies **AC-10**, **AC-11**, **AC-14**, **AC-15**, **AC-17**
2. Topics and consent: topic twins, subscriber twins, client subscriptions, the events and audit rows, satisfies **AC-1** to **AC-9**
3. Topic sends and unsubscribe: topic fan out with the snapshot and recheck, footer, headers, `UnsubscribeToken`, the two unsubscribe operations, the console unsubscribe page, satisfies **AC-16**, **AC-18**, **AC-19**, **AC-20**
4. Limits and the rest of the send: the refusals of AC-12, the daily limit, the agent rule, the management send twins and `email.list_sends`, `email_message.list` filters, satisfies **AC-12**, **AC-13**, **AC-17**, **AC-23**, **AC-24**
5. Project SMTP: the table, four operations, `EffectiveSmtp` in auth emails, sends and the template test, `IsConfiguredAsync(project)`, satisfies **AC-21**, **AC-22**
6. Console Email page: Send, Topics, SMTP tabs, satisfies **AC-27**
7. Close: cleanup consumers and trim, leak test, metrics, contract and SDK regeneration, SDK integration tests, docs and samples, smoke step, pinned lists, satisfies **AC-25**, **AC-26**, **AC-28**

## Consequences

**Positive**:
- Apps send transactional and topic email with one call, from a backend, a function or the console, and every recipient is a real user of the app.
- Consent is safe by default: opt in, one click out, and a no that sticks.
- Projects can send from their own domain and relay, auth emails included.
- Everything reuses spec 0017's sender, retries and records, and feature 65 grows from the same tables.

**Negative / tradeoffs**:
- A send to a large topic makes one row and one job per recipient; fine at the daily limit's scale, not a bulk mail engine.
- Sending is at least once, as spec 0017.
- Raw addresses cannot be mailed; an app that wants that must make users first.
- The unsubscribe page lives on the console's address and shows Orvano's look, not the app's; an app can build its own page on the two anonymous operations.
- The limit counts estimates, so skipped users still use up room.

**Neutral**:
- 30 operations, nine events, eight error codes, two ID prefixes, a new seam.
- The console's Email page stops being a stub; feature 65 adds tabs to it.

## Amendments

- 2026-12-11, during the build: a private SMTP host answers `502` `email.send_failed` (AC-21), the code a failed test send already answers; there is no `email.smtp_failed`.
- 2026-12-11, during the build: the unsubscribe operations carry no new `.NamesProjectInToken()` mark. They are `.AllowAnonymous()` `client` operations without `.RequiresProject()`, which `AccessCoverage` already accepts, and they read the project from the token.
- 2026-12-11, during the build: `Email:Sending:Concurrency` is not a setting. A job's concurrency is fixed in its definition, so `email.send_message` runs at most 4 at once per process (AC-15).
- 2026-12-11, during the build: AC-26 checks the rows this feature writes. Auth's own `user.created` event and its audit row carry the address the user was made with (spec 0016), as they did before this spec; no send, topic, subscription or SMTP row does.
- 2026-12-11, during the build: the two docs pages live at `/docs/email/sending/` and `/docs/email/topics/` and sit in the Start here sidebar group after Account emails, beside the other email pages.

## Follow-up

- [ ] Let an app point `unsubscribe_url` at its own page (a project setting), if developers ask.
- [ ] Per send `List-Unsubscribe` `mailto:` support, if a large provider requires it.
- [ ] An instance wide daily cap across all projects, if one instance hosts many untrusted projects.
