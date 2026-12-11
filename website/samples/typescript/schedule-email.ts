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
