// Manages users from your own backend with the TypeScript SDK: creates a user with labels, finds them by label,
// changes their labels, blocks and unblocks them, lists and ends their sessions, then deletes them.
// Run it on your server with Node 26:
// ORVANO_URL=https://orvano.example.com ORVANO_API_KEY=ork_... ORVANO_PROJECT=prj_... node manage-users.ts
// The key needs the scopes auth.read and auth.write.
import { createAdminClient } from "orvano/server";

const url = process.env.ORVANO_URL;
const apiKey = process.env.ORVANO_API_KEY;
const project = process.env.ORVANO_PROJECT;
if (!url || !apiKey || !project) {
  console.error(
    "Set ORVANO_URL to your server's address, ORVANO_API_KEY to a server key with auth.read and auth.write, and ORVANO_PROJECT to its project.",
  );
  process.exit(1);
}

const admin = createAdminClient({ url, project, apiKey });

// 1. A user with two labels. Labels are lowercase: letters, digits, _ and -, at most 20 per user.
const user = await admin.user.create({
  email: `ada+${crypto.randomUUID()}@example.com`,
  labels: ["beta", "pro"],
});
await admin.user.createSession(user.id, {});

// 2. Find users by label (or search by ID or part of the email, or filter by blocked).
const page = await admin.user.list({ label: "pro", limit: 20 });
console.log(`${page.data.length} users hold the pro label`);

// 3. labels replaces the whole set. The next request the user makes sees it; their token at its next refresh.
const changed = await admin.user.update(user.id, { labels: ["admin", "pro"] });
console.log(`Labels now: ${changed.labels.join(", ")}`);

// 4. Blocking ends every session at once and refuses every sign in until you unblock.
await admin.user.update(user.id, { blocked: true });
const live = await admin.user.listSessions(user.id);
console.log(`Live sessions while blocked: ${live.data.length}`);
await admin.user.update(user.id, { blocked: false });

// 5. Delete the user with their sessions, links and identities. This cannot be undone.
await admin.user.delete(user.id);
console.log(`Deleted ${user.id}`);
