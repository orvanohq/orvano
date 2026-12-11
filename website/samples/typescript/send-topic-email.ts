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
