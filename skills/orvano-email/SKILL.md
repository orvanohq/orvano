---
name: orvano-email
description: Use when an app on Orvano must email its users (receipts, notices, news to a topic) or let users choose which email they get. Sends from a backend with a server key, with topics, subscriptions, templates and variables, scheduling and the daily limit, and says what a person must set up first.
license: MIT
compatibility: Needs an Orvano server, CLI and SDKs from the same release. An installed copy names that release in metadata.orvano-version.
---

# Email the app's users

Orvano emails a project's users through an SMTP server the instance or the project already has. You send to a list of user IDs (mail the user expects, such as a receipt) or to a topic (a list users join and leave, such as news). Orvano fills in each address, renders one email per recipient, sends them in the background and records how each went. Only a backend with a server key, or a member in the console, sends; an app signed in as a user never can.

## When to use

- The app must send a receipt, a notice or news to its users, now or at a set time.
- Users must be able to join and leave lists of email (topics) from the app.
- You need a reusable email the team can edit without a deploy (a template with variables).
- Sign in emails (verification, magic link, passcode, reset) are sent by Orvano itself: use `orvano-auth-nextjs` or `orvano-auth-flutter` for those flows. Their wording is edited on the console's **Auth** page or with `orvano email auth-templates`.
- Work that runs on a schedule or on an event is a function: read `orvano-functions`, then send from it as below.

## Before you write code

These need a person; check them and say exactly what is missing.

1. **SMTP.** A project uses its own SMTP settings (console **Email** page, **SMTP** tab, admin only), else the instance's (**Instance settings**, **Email**, admin only). Without either, a send answers `409` `email.smtp_not_configured`. A project's own SMTP host must be on the public internet. Never ask for an SMTP password in chat.
2. **A server key** with `email.write` (and `email.read` to read sends back; `auth.write` too if the backend also creates users or subscribes them). A person creates it in the console's project **Settings** and puts it in the backend's environment as a server only variable. You never see or commit it.
3. **Where the send runs.** A backend: a Next.js Server Action or Route Handler, an API server, a job or an Orvano function. Never the browser or a phone app.

For local work, `orvano dev` points the instance's email at a local inbox (Mailpit), so every email lands there whatever the address; `orvano dev status --json` names its `mail_url`.

```bash
orvano email project-smtp get
orvano email topics list
orvano email templates list
```

## SDK calls

### Topics, subscribers and sends

<!-- sample: typescript/send-topic-email.ts -->
```ts
// Sends email to your users from your own backend with the TypeScript SDK: makes a topic, subscribes a user to it,
// sends to that topic, then sends a receipt to one user and reads how both sends went.
// Run it on your server with Node 26:
// ORVANO_URL=https://orvano.example.com ORVANO_API_KEY=ork_... ORVANO_PROJECT=prj_... node send-topic-email.ts
// The key needs the scopes auth.write, email.read and email.write, and the project or the instance needs SMTP settings.
import { createAdminClient } from "orvano/server";

const url = process.env.ORVANO_URL;
const apiKey = process.env.ORVANO_API_KEY;
const project = process.env.ORVANO_PROJECT;
if (!url || !apiKey || !project) {
  console.error(
    "Set ORVANO_URL to your server's address, ORVANO_API_KEY to a server key with auth.write, email.read and email.write, and ORVANO_PROJECT to its project.",
  );
  process.exit(1);
}

const admin = createAdminClient({ url, project, apiKey });

// 1. A topic users can join and leave themselves. The key is what your code and your users' apps use.
const topic = await admin.topic.create({
  key: `news-${Date.now()}`,
  name: "Product news",
  description: "What we shipped this month.",
  self_service: true,
});

// 2. Your backend may subscribe a user. If the user opted out before, this answers email.subscriber_opted_out:
//    only the user can come back.
const user = await admin.user.create({
  email: `ada+${crypto.randomUUID()}@example.com`,
});
await admin.topic.addSubscriber(topic.key, { user_id: user.id });

// 3. A topic send goes to everyone subscribed right now. Orvano adds the unsubscribe link and the
//    List-Unsubscribe headers, and skips anyone who leaves before their email goes out.
const news = await admin.email.send({
  topic: topic.key,
  subject: "{{topic_name}}: what's new in {{app_name}}",
  text: "Hi {{email}},\n\nHere is what we shipped this month.\n\nLeave this list: {{unsubscribe_url}}",
  html: "<p>Here is what we shipped this month.</p>",
});
console.log(`Topic send ${news.id}: ${news.recipients.estimated} recipients`);

// 4. A send to user IDs is for mail the user expects, such as a receipt. It ignores topics and opt outs.
const receipt = await admin.email.send({
  user_ids: [user.id],
  subject: "Your receipt from {{app_name}}",
  text: "Thanks for your order.",
  reply_to: "billing@example.com",
});

// 5. The fan out and the emails run in the background: status goes queued, sending, then done.
const now = await admin.email.getSend(receipt.id);
console.log(
  `Receipt ${now.id} is ${now.status}: ${now.recipients.sent} sent, ${now.recipients.failed} failed`,
);
```

- `createAdminClient` from `orvano/server` takes `url`, `project` and `apiKey`, read from the server's environment.
- `admin.topic.create` makes a topic: `key` (lowercase letters, digits, `_` and `-`; it never changes), `name`, optional `description`, and `self_service` (on by default; off means only your backend puts people on it). A project holds up to 100 topics.
- `admin.topic.addSubscriber` puts a user on a topic. It answers `409` `email.subscriber_opted_out` for a user who left: only that user can join again. Never work around it.
- `admin.email.send` takes exactly one of `topic` or `user_ids` (1 to 500 users). A topic send goes to everyone subscribed when it goes out and carries the user's own unsubscribe link in a footer and in `List-Unsubscribe` headers; put `{{unsubscribe_url}}` in the body to place the link yourself. A `user_ids` send ignores topics and opt outs, so use it only for mail the user expects.
- Content is `subject` (one line, up to 200 characters), `text` (required) and optional `html` and `reply_to`. Built in variables: `{{app_name}}`, `{{email}}`, and in a topic send `{{topic_name}}` and `{{unsubscribe_url}}`.
- The send answers at once with `status` `queued`; `admin.email.getSend` shows it move to `sending` and `done` (or `canceled` with the reason in `error`) with counts of `queued`, `sent`, `failed` and `skipped`. Blocked users, users with no email and subscribers who left before their email went out are skipped.

### Templates and variables

<!-- sample: typescript/send-template-email.ts -->
```ts
// Sends a saved email template with your own values from your backend with the TypeScript SDK: makes the
// order-shipped template the first time, then sends it to one user with the order's number and carrier.
// Run it on your server with Node 26:
// ORVANO_URL=https://orvano.example.com ORVANO_API_KEY=ork_... ORVANO_PROJECT=prj_... node send-template-email.ts usr_...
// The key needs the scopes email.read and email.write, and the project or the instance needs SMTP settings.
import { createAdminClient, OrvanoApiError } from "orvano/server";

const url = process.env.ORVANO_URL;
const apiKey = process.env.ORVANO_API_KEY;
const project = process.env.ORVANO_PROJECT;
const userId = process.argv[2];
if (!url || !apiKey || !project || !userId?.startsWith("usr_")) {
  console.error(
    "Set ORVANO_URL, ORVANO_API_KEY (a server key with email.read and email.write) and ORVANO_PROJECT, and pass a user ID (usr_...).",
  );
  process.exit(1);
}

const admin = createAdminClient({ url, project, apiKey });

// 1. Read the template, or make it the first time. {{order_id}} and {{carrier}} are variables of your own;
//    {{app_name}} and {{email}} are filled by Orvano for each recipient.
try {
  await admin.template.get("order-shipped");
} catch (error) {
  if (
    !(error instanceof OrvanoApiError) ||
    error.code !== "email.template_not_found"
  ) {
    throw error;
  }
  await admin.template.create({
    key: "order-shipped",
    name: "Order shipped",
    subject: "Your {{app_name}} order {{order_id}} is on its way",
    text: "Hi {{email}},\n\nOrder {{order_id}} left our warehouse with {{carrier}}.",
    html: "<p>Order <strong>{{order_id}}</strong> left our warehouse with {{carrier}}.</p>",
  });
}

// 2. Send it with a value for every variable of your own. A value is inserted as text: in the HTML part it is
//    encoded, so a value can never add markup, and Orvano never reads it as a template again.
const send = await admin.email.send({
  user_ids: [userId as `usr_${string}`],
  template: "order-shipped",
  variables: { order_id: "A-1042", carrier: "DHL" },
});
console.log(`Send ${send.id} uses template ${send.template}: ${send.status}`);

// 3. The send copied the template when it was made, so editing the template now changes only later sends.
```

- A template has a `key`, `name`, `subject`, `text` and optional `html`, and may use up to 50 variables of your own. A variable is `{{ name }}` in lowercase snake case such as `{{order_id}}`; `{{OrderId}}` or `{{order-id}}` is not a variable and is sent as written. A project keeps at most 200 templates.
- Send with `template` instead of `subject` and `text`, and give a string for every variable of your own in `variables`. A missing value answers `400` naming each missing one; setting a built in variable such as `email` answers `400`.
- A value is rendered once, HTML encoded in the HTML part and never read as a template again, so user input is safe as a value. Never build the subject or body by pasting user input into the template text.
- A send copies the template when it is made: editing or deleting the template later changes only later sends. A template that uses `{{topic_name}}` or `{{unsubscribe_url}}` is `topic_only` and can go only to a topic.

### Scheduling, cancel and the log

<!-- sample: typescript/schedule-email.ts -->
```ts
// Schedules a topic email for tomorrow at 09:00 UTC with the TypeScript SDK, prints its status, and, when run
// with --cancel, cancels it again. Then lists how each recipient of an earlier send fared, without addresses.
// Run it on your server with Node 26:
// ORVANO_URL=https://orvano.example.com ORVANO_API_KEY=ork_... ORVANO_PROJECT=prj_... node schedule-email.ts news [--cancel]
// The key needs the scopes email.read and email.write.
import { createAdminClient } from "orvano/server";

const url = process.env.ORVANO_URL;
const apiKey = process.env.ORVANO_API_KEY;
const project = process.env.ORVANO_PROJECT;
const topic = process.argv[2];
const cancel = process.argv.includes("--cancel");
if (!url || !apiKey || !project || !topic) {
  console.error(
    "Set ORVANO_URL, ORVANO_API_KEY (a server key with email.read and email.write) and ORVANO_PROJECT, and pass a topic key.",
  );
  process.exit(1);
}

const admin = createAdminClient({ url, project, apiKey });

// 1. Tomorrow at 09:00 UTC. send_at may be up to 30 days ahead; give it with any offset, Orvano stores UTC.
const tomorrow = new Date();
tomorrow.setUTCDate(tomorrow.getUTCDate() + 1);
tomorrow.setUTCHours(9, 0, 0, 0);

// 2. A topic send goes to the users subscribed at send_at, so people who join before then get it too.
const send = await admin.email.send({
  topic,
  subject: "{{topic_name}}: this week at {{app_name}}",
  text: "Here is what happened this week.\n\nLeave this list: {{unsubscribe_url}}",
  send_at: tomorrow.toISOString(),
});
console.log(`Send ${send.id} is ${send.status} for ${send.send_at}`);

// 3. Until it starts, any caller who may send in the project may cancel it. A canceled send stays canceled.
if (cancel) {
  const canceled = await admin.email.cancelSend(send.id);
  console.log(
    `Send ${canceled.id} is ${canceled.status} at ${canceled.canceled_at}`,
  );
}

// 4. How each recipient of a send fared: user IDs, status, attempts and the mail server's error, no addresses.
const sends = await admin.email.listSends({ limit: 5 });
const done = sends.data.find((s) => s.status === "done");
if (done) {
  const messages = await admin.email.listMessages(done.id, { limit: 50 });
  for (const message of messages.data) {
    console.log(
      `${message.user_id}: ${message.status} after ${message.attempts} attempts`,
    );
  }
}
```

- `send_at` is an RFC 3339 time up to 30 days ahead; a past time or one further out answers `400`. The send stays `scheduled` until then, and a topic send goes to whoever is subscribed at `send_at`.
- `admin.email.cancelSend` stops a send that has not started; one that has answers `409` `email.send_not_cancelable`. A canceled send stays canceled; make a new one.
- A scheduled send is checked again when due: if its server key was revoked or lost `email.write`, or the member who made it is no longer a developer or admin, it is canceled then. A key that only expired still sends.
- `admin.email.listSends` and `admin.email.listMessages` read the log by user ID, with no addresses. The console's **Email** page, **Log** tab, shows every email of the last 30 days.

### Subscriptions in the app

A signed in user reads and changes their own topics from the app with the ordinary client, no key:

<!-- sample: dart/email_topics.dart -->
```dart
// Lists the topics a signed in user can see, subscribes them to one and leaves it again, as your app would.
// Run it with Dart 3.8 or later:
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... ORVANO_EMAIL=... ORVANO_PASSWORD=... dart run email_topics.dart
import 'dart:io';

import 'package:orvano/orvano.dart';

Future<void> main() async {
  final endpoint = Platform.environment['ORVANO_URL'];
  final project = Platform.environment['ORVANO_PROJECT'];
  final email = Platform.environment['ORVANO_EMAIL'];
  final password = Platform.environment['ORVANO_PASSWORD'];
  if (endpoint == null ||
      project == null ||
      email == null ||
      password == null) {
    stderr.writeln(
      'Set ORVANO_URL, ORVANO_PROJECT, ORVANO_EMAIL and ORVANO_PASSWORD.',
    );
    exit(1);
  }

  final orvano = Orvano(endpoint: endpoint, project: project);
  try {
    await orvano.auth.signInWithPassword(email: email, password: password);

    // Every topic the project marked self service, plus any other topic the user is on.
    final topics = await orvano.emailSubscription.list();
    for (final topic in topics.data) {
      print(
        '${topic.topic}: ${topic.name} (${topic.subscribed ? 'subscribed' : 'not subscribed'})',
      );
    }

    if (topics.data.isNotEmpty) {
      final first = topics.data.first.topic;
      await orvano.emailSubscription.subscribe(topic: first);

      // Leaving works on every topic the user can see, and the server cannot undo it.
      await orvano.emailSubscription.unsubscribe(first);
      print('left $first');
    }
  } on OrvanoApiException catch (e) {
    stderr.writeln('${e.code}: ${e.hint ?? e.detail}');
    exitCode = 1;
  } finally {
    await orvano.close();
  }
}
```

- `orvano.emailSubscription.list` answers every self service topic plus any other topic the user is on, each with `subscribed`. `orvano.emailSubscription.subscribe` joins a self service topic; `orvano.emailSubscription.unsubscribe` leaves any topic the user is on, and your backend cannot undo that.
- The TypeScript client has the same three calls on its `emailSubscription` service. Only a signed in user may call them; a key, an agent or a guest gets `403`.
- The unsubscribe link opens a confirm page in the console; opening it changes nothing, so link scanners cannot unsubscribe anyone.

### MCP tools and the CLI

- `list_email_templates` (`email.read`) lists templates with their variables, without bodies.
- `create_email_template` (`email.write`) makes one; try it with `dry_run: true` first.
- `send_test_email` (`email.write`) sends a saved template to the person who issued your agent token, never to an address you name, and answers `to` as `null`. At most 10 an hour; then `429` with `Retry-After`.
- An agent token may only dry run a real send: without `Orvano-Dry-Run` it answers `403` `agent.approval_required`. Topics have no MCP tool; the backend code or a person makes them.

With the CLI signed in as a developer, the generated `orvano email` commands cover the same, and every change takes `--dry-run`:

```bash
orvano email topics create --key news --name News --self-service --dry-run
orvano email templates get order-shipped
orvano email templates test order-shipped
orvano email send --topic news --template weekly-news --dry-run
orvano email sends list
orvano email sends cancel snd_01jf8k2m4q0000000000000000
orvano email topics list-subscribers news --state opted_out
```

Further reading: `get_doc email/sending`, `get_doc email/topics`, `get_doc email/templates`, `get_doc email/scheduling`, `get_doc start/email`.

## Common mistakes

- Sending from app code, or putting a server key (`ork_`), an agent token (`ora_`) or a function secret in the app, a public variable or a committed file. Sends run only on a backend with the key in its environment.
- Using a `user_ids` send for news or marketing to get around topics: it skips opt outs and unsubscribe links. Use a topic.
- Re-subscribing a user who opted out, by any route. `email.subscriber_opted_out` is final for your backend.
- Passing the daily limit: 10,000 recipients per project in any 24 hours by `send_at` (`Email:Sending:DailyRecipientLimit`), skipped recipients included, answers `429` `email.send_limit_reached` with when room frees up. A topic that grows past it by `send_at` cancels the send then.
- A template variable missing from `variables`, a name with capitals or hyphens, or a value for a built in variable.
- Expecting a template edit to change a send already made or scheduled. It does not.
- Real sends from an agent token (`agent.approval_required`) or test sends to other addresses. Use `dry_run` and `send_test_email`.
- Treating `sent` as delivered: it means the SMTP server accepted the email. A failed email is retried for up to 24 hours; read the log for the server's answer.
- Assuming SMTP works because the code compiles. A missing setup answers `email.smtp_not_configured`, and only an admin can fix it.

## Before you finish

- [ ] Every send runs on a backend with a server key from its environment; no server key, agent token or secret is in app code or committed files.
- [ ] News goes to a topic, `user_ids` sends carry only mail the user expects, and nothing subscribes a user who opted out.
- [ ] Every template variable of your own gets a value in every send, and templates were checked with `send_test_email` or `orvano email templates test`.
- [ ] Sends were tried with a dry run, and the expected volume stays under the daily recipient limit.
- [ ] You told the person what only they can do: SMTP settings, the server key and its scopes.
- [ ] Rules are set on any new table or bucket the feature added, types were regenerated after a schema change, and the app and backend build.
