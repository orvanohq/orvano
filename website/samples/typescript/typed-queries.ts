// Typed queries with the TypeScript SDK (spec 0036). orvano-types.ts beside this file is what
// `orvano types --lang ts --out orvano-types.ts` writes for a project with posts and authors; run it again after
// every migration. Run this with Node 26:
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... node typed-queries.ts
import { createClient, OrvanoRowHiddenError } from "orvano";

import type { Database, PostStatus } from "./orvano-types.ts";

const url = process.env.ORVANO_URL;
const project = process.env.ORVANO_PROJECT;
if (!url || !project) {
  console.error(
    "Set ORVANO_URL to your server's address and ORVANO_PROJECT to your project's ID.",
  );
  process.exit(1);
}

// The Database type argument makes db.from() know every table, column and value type.
const orvano = createClient<Database>({ url, project, storage: null });
await orvano.auth.signUpWithPassword({
  email: `ada+${crypto.randomUUID()}@example.com`,
  password: `correct horse ${crypto.randomUUID()}`,
});

// insert takes PostInsert: title is required, the rest are optional. It answers the full Post.
const post = await orvano.db.from("posts").insert({ title: "Hello, types" });
console.log(`Created ${post.id} as ${post.status}`);

// A literal select narrows each row: { id: string; title: string; author: { name: string } | null }.
const status: PostStatus = "published";
const { data, next_cursor } = await orvano.db
  .from("posts")
  .select("id, title, author_id(name)")
  .eq("status", status)
  .gte("created_at", new Date(Date.now() - 7 * 24 * 3600 * 1000))
  .order("created_at", { desc: true })
  .limit(20);
for (const row of data) {
  console.log(`${row.title} by ${row.author?.name ?? "nobody"}`);
}
console.log(next_cursor === null ? "That was all." : "There is more.");

// all() follows next_cursor for you; count() sends only the filters.
for await (const row of orvano.db.from("posts").select("title").all()) {
  console.log(`Every post: ${row.title}`);
}
const published = await orvano.db.from("posts").eq("published", true).count();
console.log(`${published} published posts`);

// Writes target one row by ID. update takes PostUpdate; null clears a nullable column.
await orvano.db.from("posts").update(post.id, { body: null, views: 1 });
const found = await orvano.db.from("posts").find(post.id);
console.log(found === null ? "Gone." : `Still there: ${found.title}`);
await orvano.db.from("posts").delete(post.id);

// A table you may create in but not read answers only the new row's ID.
try {
  await orvano.db.from("authors").insert({ name: "Ada" });
} catch (error) {
  if (error instanceof OrvanoRowHiddenError) {
    console.log(`Created ${error.ids.join(", ")}, which you may not read.`);
  } else {
    throw error;
  }
}
