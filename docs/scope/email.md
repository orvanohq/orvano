# Scope: Email

Email over SMTP: first the thin strand auth needs, then templates, topics, scheduling and a delivery log. Part of the [Orvano scope](index.md).

## M2 (Phase 1: Foundation)

### 19. SMTP & auth emails · done
The thin email strand sign in depends on: one SMTP config for the instance and the four built in auth emails.
**Done when:** the instance SMTP settings can be saved and checked with a send test email button; verification, magic link, passcode and reset emails send through it from built in templates that can be edited in the console; a failed send shows the SMTP error.
**From spec 0017:** features 20 and 23 send their emails through `IAuthEmails.QueueAsync` (in `Orvano.Contracts`) inside their own transaction; the console account emails that specs 0010 and 0011 handed here moved to feature 102.
Spec [0017](../specs/0017-smtp-auth-emails/index.md) · code in `server/src/Modules/Orvano.Modules.Email/`
- [x] Design it (spec): `/architect smtp & auth emails`
- [x] Build it: `/develop smtp & auth emails`
  - [x] The thread: the Email module, encrypted SMTP settings, the test email through MailKit with the SMTP error, Mailpit, the console Email section (AC-1 to AC-6, AC-19)
  - [x] Templates: built in defaults, rules, renderer, the template endpoints and the console editor with preview (AC-7 to AC-11, AC-20)
  - [x] The seam: `IAuthEmails`, the send job with retries, email records, the list, trim and project cleanup, Recent emails (AC-12 to AC-16, AC-20)
  - [x] Close: leak test, marks, metrics, contract and SDKs, smoke test, docs, amendments (AC-17, AC-18, AC-21, AC-22)
- [x] Verify it: `/check verify smtp & auth emails`

### 102. Console account emails · Beta · done
Emails for the people who run the instance, on top of the SMTP strand of feature 19 (from spec 0017).
**Done when:** an invitation emails its link to the invitee (the link can still be copied); a console account can reset its password from a link emailed from the sign in page; the links use a canonical public URL setting instead of the request's host.
Spec [0024](../specs/0024-console-account-emails/index.md) · code in `server/src/Modules/Orvano.Modules.Email/AccountEmails/` and `server/src/Modules/Orvano.Modules.Auth/AccountReset/`
- [x] Design it (spec): `/architect console account emails`
- [x] Build it: `/develop console account emails`
  - [x] The thread: `Api:PublicUrl`, the `IAccountEmails` seam and send job, invite emails from the Members page (AC-1 to AC-4, AC-6, AC-7, AC-17)
  - [x] Status: invitation email status, the account email list and trim, Recent account emails (AC-5, AC-8, AC-9, AC-19)
  - [x] Reset: recovery and reset endpoints, the forgot and reset password pages (AC-10 to AC-14, AC-18)
  - [x] Close: leak test, marks, metrics, contract and SDKs, smoke test, docs, amendments (AC-15, AC-16, AC-20, AC-21)
- [x] Verify it: `/check verify console account emails`
- [x] Test it: `/test console account emails`

## M5 (Phase 2: Core services)

### 64. Email sending & topics · Beta · done
Send to users, lists and topics from trusted callers only.
**Done when:** a server key, a function or the console can send to a user, a list of users or a topic; clients cannot send; the SDKs manage the signed in user's topic subscriptions; topic emails carry a working unsubscribe link; a project can override the instance SMTP settings.
Spec [0054](../specs/0054-email-sending-topics/index.md) · code in `server/src/Modules/Orvano.Modules.Email/` (`Topics/`, `Sends/`, `Unsubscribe/`, `Smtp/`) and `console/src/email/`
- [x] Design it (spec): `/architect email sending & topics`
- [x] Build it: `/develop email sending & topics`
  - [x] The thread: tables, IDs, the Auth seam, a user send fanned out to Mailpit (AC-10, AC-11, AC-14, AC-15, AC-17)
  - [x] Topics and consent: topic and subscriber twins, client subscriptions (AC-1 to AC-9)
  - [x] Topic sends and unsubscribe: snapshot, recheck, footer, headers, token, unsubscribe page (AC-16, AC-18 to AC-20)
  - [x] Limits: refusals, the daily limit, agents, management twins, list filters (AC-12, AC-13, AC-23, AC-24)
  - [x] Project SMTP: settings, private host guard, effective settings everywhere (AC-21, AC-22)
  - [x] Console Email page: Send, Topics, SMTP (AC-27)
  - [x] Close: cleanup, leaks, metrics, contract and SDKs, docs, smoke, pinned lists (AC-25, AC-26, AC-28)
- [x] Verify it: `/check verify email sending & topics`
- [x] Test it: `/test email sending & topics`

### 65. Email templates, scheduling & log · in-progress
Reusable templates, scheduled sends and a record of what went out, with the console pages for all of it. Alpha, with Beta rigor for template rendering of untrusted values, scheduled sends acting for their creator later, and log contents.
**Done when:** templates with `{{variables}}` have a live preview and a test send; an email can be sent now or scheduled; the delivery log shows queued, sent and failed with the SMTP error; the console Email pages cover templates, topics, compose and the log.
Spec [0056](../specs/0056-email-templates-scheduling-log/index.md) · code in `server/src/Modules/Orvano.Modules.Email/` (`AppTemplates/`, `Sends/`, `Messages/`) and `console/src/email/`
- [x] Design it (spec): `/architect email templates, scheduling & log`
- [ ] Build it: `/develop email templates, scheduling & log`
  - [ ] The thread: tables, the ID, template create and get, a template send with variables to Mailpit (AC-1, AC-2, AC-5 to AC-8)
  - [ ] Templates and scheduling: the twins, the test send, `send_at`, the limit by send time, cancel, the dispatch check with `IActorStanding` (AC-3, AC-4, AC-9 to AC-13)
  - [ ] Log: the `user_id` filter, `email.list_messages`, redaction (AC-14 to AC-16)
  - [ ] Console: Templates, editor, Send with templates and schedule, Log (AC-20)
  - [ ] Close: cleanup, leaks, access, contract and SDKs, docs, smoke, pinned lists (AC-17 to AC-19, AC-21)
- [ ] Verify it: `/check verify email templates, scheduling & log`
- [ ] Test it: `/test email templates, scheduling & log`

## Deferred
- **Push notifications**: through FCM and APNs
- **SMS**: through a provider such as Twilio
- **Provider APIs with bounce webhooks**: delivery and bounce tracking beyond SMTP
- **In app inbox**: messages shown inside the app
