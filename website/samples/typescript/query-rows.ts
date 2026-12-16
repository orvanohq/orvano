// Creates, reads, filters, pages, counts, updates and deletes rows of a table with the TypeScript SDK, as a signed in
// app user. It expects a table posts (title text, published boolean, author_id relation to authors) whose rules let
// users create rows and owners change them. Run it with Node 26:
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... node query-rows.ts
import { createClient, isOrvanoError } from "orvano";

const url = process.env.ORVANO_URL;
const project = process.env.ORVANO_PROJECT;
if (!url || !project) {
  console.error(
    "Set ORVANO_URL to your server's address and ORVANO_PROJECT to your project's ID.",
  );
  process.exit(1);
}

const client = createClient({ url, project, storage: null });
await client.auth.signUpWithPassword({
  email: `ada+${crypto.randomUUID()}@example.com`,
  password: `correct horse ${crypto.randomUUID()}`,
});

// Orvano sets id, created_at, updated_at and owner_id (you, the signed in user).
const post = await client.row.create("default", "posts", {
  title: "Hello, rows",
  published: false,
});
console.log(`Created ${String(post.id)}, owned by ${String(post.owner_id)}`);

// Many rows at once: all are checked first, then all are inserted or none.
await client.row.createMany("default", "posts", {
  rows: [
    { title: "Second", published: true },
    { title: "Third", published: true },
  ],
});

// Filter, sort and pick fields; author_id(name) pulls each post's author in as `author`.
const page = await client.row.list("default", "posts", {
  filter: "published.eq.true,title.contains.ir",
  sort: "-created_at",
  select: "id,title,author_id(name)",
  limit: 20,
});
for (const row of page.data) {
  console.log(`${String(row.title)} by ${JSON.stringify(row.author)}`);
}

// listAll follows next_cursor for you, page after page.
for await (const row of client.row.listAll("default", "posts", {
  select: "title",
})) {
  console.log(`Every post: ${String(row.title)}`);
}

const { count } = await client.row.count("default", "posts", {
  filter: "published.eq.true",
});
console.log(`${count} published posts`);

// An update merges: columns you leave out keep their values.
const id = String(post.id);
await client.row.update("default", "posts", id, { published: true });

// Mistakes come back with the field and a hint, such as a misspelt column.
try {
  await client.row.list("default", "posts", { filter: "titel.eq.Hello" });
} catch (error) {
  if (isOrvanoError(error, "db.column_not_found")) {
    console.log(`No such column: ${error.hint}`);
  }
}

await client.row.delete("default", "posts", id);
