# 0054. Email sending and topics: rationale

## Context

Spec 0017 built the SMTP strand for auth emails: one instance setting, a sender on MailKit with failure classes, a renderer for `{{ name }}`, a retry plan and a record per email (`email.messages`). Spec 0024 added instance account emails on the same parts. Neither lets an app send its own email, which the design spec lists as a core v1 service: send to a user, a list of users or a topic, from server keys, functions and the console only, with SDKs managing the signed in user's topic subscriptions, automatic unsubscribe links, and SMTP overridable per project.

Several forces meet here. Sending on a tenant's behalf is the classic way a shared server gets used for spam: a leaked key, a careless loop, or an agent testing its own code could mail thousands of real people, and the instance's domain pays for it. Topic email is regulated in most places (CAN-SPAM, the EU's ePrivacy rules, and since 2024 Gmail and Yahoo's bulk sender rules, which require RFC 8058 one click unsubscribe), so the unsubscribe path must work without a sign in, must not be triggered by link scanners, and a person's "no" must not be quietly reversed by the app's backend. The Email module must not read Auth's tables, yet it needs each user's address at the moment of sending. And spec 0017's per email job already handles retries and the at least once rule, so a new path should reuse it rather than build a second sender.

Feature 65 follows with templates, scheduling and the delivery log page, so this spec must leave room for them without building them: the send keeps its content inline, the variable syntax stays the same, and messages keep living in `email.messages`.

Not deciding leaves apps with no way to email their users except their own SMTP code, which loses the retries, the records, the per project settings and every consent rule.

## Options considered

### Option 1: A send record that fans out into spec 0017's per message rows and jobs (chosen)

A send is one row holding the content and the target. A job expands it in batches into one `email.messages` row and one send job per recipient, each sent and retried exactly like an auth email. Topics and subscriptions are Email tables keyed by user ID; addresses come from Auth through a read only seam at fan out time.

**Pros**:
- One sender, one retry plan, one record per email, one list for feature 65's log.
- Each message fails, retries and is counted on its own; a crash in the middle of a large topic resumes from a bookmark.
- Addresses are read at fan out time, minutes before the email goes out, so a deleted or blocked user is skipped; an address changed after the fan out is not picked up by that send.

**Cons**:
- One job per recipient: fine at the daily limit's scale, heavy for very large lists.
- A second level of state (the send, then its messages) to report.

### Option 2: One job per send that loops over recipients itself

The send job reads recipients and sends to each in turn over one SMTP connection, recording outcomes as it goes.

**Pros**:
- Fewer jobs, one connection for a batch, faster for big topics.

**Cons**:
- A second sender loop beside spec 0017's, with its own retries per recipient inside one job and its own timeout handling.
- One slow or failing recipient holds up everyone after it; a crash needs per recipient bookkeeping anyway.

### Option 3: Let callers send to raw addresses, with topics as plain address lists

Accept `to` addresses directly and keep topic lists as addresses.

**Pros**:
- Simplest for an app that has addresses but no users.

**Cons**:
- A leaked key mails anyone; no tie to the app's users, their deletion, their blocked state or their consent.
- The design spec names users, lists of users and topics users subscribe to, not addresses.

## Rationale

Option 1 keeps exactly one way an email leaves Orvano. Spec 0017 already worked out the hard parts (when a failure is permanent, how long to retry, how to avoid holding a project across an SMTP conversation, how to keep secrets out of jobs), and every one of them applies unchanged to a message of a send. The cost is a job per recipient, which the daily limit keeps well within what the job queue handles; a bulk engine can replace the expansion later without changing the API.

Recipients are users, never addresses, because that is what the design spec says and because it turns most abuse into a non issue: a key can only reach people who signed up to that app. The daily recipient limit, the 500 user cap per call and the agent rule cover the rest of the abuse surface. Agents are kept to dry runs because mailing real people cannot be rolled back, which is exactly the class of change spec 0033 holds back from agents.

Consent is opt in with a sticky opt out because that is the rule regulators and mail providers enforce, and because an app backend that subscribes people at sign up (a common pattern) must not be able to undo an unsubscribe by running again. Keeping the opt out as a row, rather than deleting the subscription, is what makes this enforceable. The unsubscribe token is a keyed hash with no expiry because unsubscribe links must keep working for weeks or months, and because it needs no table; it can only ever take one user off one topic, so a leaked link harms nothing else. Unsubscribing by `GET` was ruled out because link scanners and mail previews fetch every link. The human page sits in the console's entry pages because the console is already served on the instance's public address and already has anonymous pages; a project setting for the app's own page is a follow up.

The project SMTP row is a whole second setting rather than an overlay of the instance's, so a project never mixes its own address with the instance's credentials, and a failing project setting fails loudly instead of quietly sending from the instance's domain. Changing it is admin only and the host is checked against private addresses, because a project setting is a place the server connects to on a member's word.

### Runners up for the smaller calls

- **Topic snapshot at the send's time** vs every subscriber at fan out time: a snapshot makes the estimate the limit counted an upper bound and stops a subscriber who joined a second after a send from getting it twice through a later rerun. The recheck before each message honors opt outs in between.
- **Skipped users counted** vs refused: a topic will always contain someone blocked or without an address; refusing the send would make topics unusable.
- **`text` required, `html` optional** vs both optional: every good email has a text part; HTML only mail scores worse with spam filters.
- **Footer added unless `{{unsubscribe_url}}` is present** vs always added: lets a designed email place its own link without a second one, while making it impossible to forget.
- **Developer for project SMTP** vs admin: spec 0011's project rule is developer for changes, and a developer can already reset any user's password, so pointing auth emails at their own relay grants no new power.
- **Addresses through `IEndUserDirectory`** vs copying addresses into Email on `user.created`/`user.updated` events: a copy is a second store of personal data to keep in step; a read at send time is always current.

### Cross check

A read only review on another model (2026-12-11) found the gaps this spec now settles: project SMTP as a server side request forgery path (now admin only, with a private address guard that connects to the address it checked), auth emails starved by a large send (a concurrency cap on send messages), the unsubscribe token in paths and query logs (a query on the API link, a fragment on the page link, a dry run that writes nothing), the topic snapshot predicate (`updated_at`, not `created_at`), a fan out that could stay `queued` forever (one run, an `error` column on its last attempt), the `429` time, an empty topic send, duplicate IDs, `201` versus `200` on subscribe, the server op names, agents on `topic.delete` and `topic.add_subscriber`, the subscriber body leaking addresses to keys, the footer per part, permanent build failures, and the master key rotation voiding links.

## References

None (the engineer's standing choice for this project: references off).
