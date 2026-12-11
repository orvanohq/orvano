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
