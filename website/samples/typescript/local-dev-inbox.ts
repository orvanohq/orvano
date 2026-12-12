// Signs a user in with an emailed code against your local dev stack, reading the code from the stack's own inbox,
// the way an end to end test of your app can. Start the stack with `orvano dev` first, then run it with Node 26:
// node local-dev-inbox.ts   (or node local-dev-inbox.ts <name> for a stack started with --name)
import { execFileSync } from "node:child_process";
import { createClient } from "orvano";

// `orvano dev status --json` names the local address, the inbox and the project the first `orvano dev` made.
type DevStatus = {
  state: string;
  url: string | null;
  mail_url: string | null;
  project: { id: string; name: string } | null;
};
const name = process.argv[2] ?? "default";
const status = JSON.parse(
  execFileSync("orvano", ["dev", "status", "--name", name, "--json"], {
    encoding: "utf8",
  }),
) as DevStatus;
if (
  status.state !== "running" ||
  !status.url ||
  !status.mail_url ||
  !status.project
) {
  console.error(
    `The local stack is ${status.state}. Start it with: orvano dev`,
  );
  process.exit(1);
}

// The SDK talks to the local stack exactly as it would to your server; only the address and project differ.
const orvano = createClient({
  url: status.url,
  project: status.project.id,
  storage: null,
});

// Every email the stack sends lands in Mailpit, whatever the address, so any test address works.
const email = `test-${Date.now()}@example.com`;
await orvano.auth.sendPasscode({ email });
console.log(`Sent a code to ${email}`);

// Read the code from the inbox through Mailpit's API, polling for up to 30 seconds.
const code = await waitForCode(status.mail_url, email);
const signedIn = await orvano.auth.signInWithPasscode({ email, code });
console.log(`Signed in as ${signedIn.user.id} in ${status.project.name}`);
await orvano.auth.endSession();

async function waitForCode(inbox: string, to: string): Promise<string> {
  const search = new URL("api/v1/search", inbox);
  search.searchParams.set("query", `to:"${to}"`);
  const deadline = Date.now() + 30_000;
  while (Date.now() < deadline) {
    const found = (await (await fetch(search)).json()) as {
      messages: { ID: string }[];
    };
    const newest = found.messages[0];
    if (newest) {
      const message = (await (
        await fetch(new URL(`api/v1/message/${newest.ID}`, inbox))
      ).json()) as { Text: string };
      // The code stands on a line of its own in the text part.
      const code = message.Text.match(/^\s*(\d{6})\s*$/m)?.[1];
      if (code) {
        return code;
      }
    }
    await new Promise((resolve) => setTimeout(resolve, 500));
  }
  throw new Error(`No code reached ${to} within 30 seconds. Look in ${inbox}`);
}
