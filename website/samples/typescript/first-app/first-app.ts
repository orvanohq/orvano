// Signs a user up, saves a note only they can read, and shows that another user does not see it. orvano-types.ts beside this
// file is what `orvano types --lang ts --out orvano-types.ts` writes for the notes table. Run it with Node 26:
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... node first-app.ts
import { createClient } from "orvano";

import type { Database } from "./orvano-types.ts";

const url = process.env.ORVANO_URL;
const project = process.env.ORVANO_PROJECT;
if (!url || !project) {
  console.error(
    "Set ORVANO_URL to your server's address and ORVANO_PROJECT to your project's ID.",
  );
  process.exit(1);
}

// Outside a browser, `storage: null` keeps the session in memory.
const app = createClient<Database>({ url, project, storage: null });

// 1. Sign up. The user is signed in at once, and every later call of this client carries their session.
const { user } = await app.auth.signUpWithPassword({
  email: `ada+${crypto.randomUUID()}@example.com`,
  password: `correct horse ${crypto.randomUUID()}`,
});
console.log(`Signed up ${user.id}`);

// 2. Create a note. Orvano sets its ID, its times and its owner: the signed in user.
const note = await app.db.from("notes").insert({ title: "Buy milk" });
console.log(`Created ${note.id}, owned by ${note.owner_id}`);

// 3. Change it, then list the user's notes, newest first.
await app.db.from("notes").update(note.id, { done: true });
const mine = await app.db
  .from("notes")
  .select("title, done")
  .order("created_at", { desc: true });
for (const row of mine.data) {
  console.log(`${row.done ? "Done" : "To do"}: ${row.title}`);
}

// 4. Sign another user up. The table's rules let only a note's owner read it, so they see none.
const other = createClient<Database>({ url, project, storage: null });
await other.auth.signUpWithPassword({
  email: `grace+${crypto.randomUUID()}@example.com`,
  password: `battery staple ${crypto.randomUUID()}`,
});
const theirs = await other.db.from("notes").select("title");
console.log(`Another user sees ${theirs.data.length} notes`);

await other.auth.endSession();
await app.auth.endSession();
