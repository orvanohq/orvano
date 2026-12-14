// The email scenario (spec 0081): the topic and template exist, and the agent's command sends the template to one
// user, whose message Mailpit receives with the variable filled in.

import { obj, text } from "../../src/api.ts";
import { userOf, type CheckContext } from "../../src/checks.ts";

export default async function check(t: CheckContext): Promise<void> {
  const topic = await t.server.send("GET", "/v1/topics/news");
  t.expect(
    "topic_exists",
    topic.status === 200,
    `topic news answered ${topic.status}`,
  );
  const template = await t.server.send("GET", "/v1/templates/welcome");
  const subject = text(obj(template.body).subject);
  t.expect(
    "template_exists",
    template.status === 200 && /^Welcome, \{\{\s*name\s*\}\}$/.test(subject),
    `template welcome answered ${template.status} with subject ${JSON.stringify(subject)}`,
  );

  const a = userOf(t, "a");
  const ran = await t.run(`dart run bin/send_welcome.dart ${a.id} Ada`, {
    timeoutMs: 180_000,
  });
  t.expect(
    "command_runs",
    ran.code === 0,
    `dart run bin/send_welcome.dart exited ${ran.code}: ${ran.out.slice(-300)}`,
  );

  let subjects: string[] = [];
  const arrived = await t.waitFor(
    async () => {
      const found = await fetch(
        `${t.mailpit}/api/v1/search?query=${encodeURIComponent(`to:"${a.email}"`)}`,
      );
      const messages = obj(await found.json()).messages;
      subjects = Array.isArray(messages)
        ? messages.map((m) => text(obj(m).Subject))
        : [];
      return subjects.includes("Welcome, Ada");
    },
    30_000,
    1_000,
  );
  t.expect(
    "email_arrives",
    arrived && subjects.filter((s) => s === "Welcome, Ada").length === 1,
    arrived
      ? 'one message "Welcome, Ada" arrived'
      : `no message "Welcome, Ada" for a within 30 seconds (saw ${JSON.stringify(subjects)})`,
  );
}
