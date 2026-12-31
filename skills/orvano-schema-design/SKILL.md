---
name: orvano-schema-design
description: Use when you create or change tables, columns, indexes or relations in an Orvano project. Plans a migration, reads its warnings, applies it through MCP or the CLI, and regenerates the row types the app queries with.
license: MIT
compatibility: Needs an Orvano server, CLI and SDKs from the same release. An installed copy names that release in metadata.orvano-version.
---

# Design tables with migrations

Every Orvano project has its own Postgres schema, and it changes only through migrations: a list of typed operations such as `create_table` or `add_column`. Orvano turns them into SQL itself. You never send raw SQL, and nothing changes until a plan is applied. Each apply runs in one transaction: every statement runs, or none does.

## When to use

- The app needs a new table, column, index or relation, or an existing one renamed, changed or dropped.
- You need row types for the app after a schema change, or the app's types no longer match the tables.
- A migration failed, went stale or waits for approval and you must decide what to do.

Use `orvano-permissions` to decide who may read and write the rows (a table with no rules answers nobody), and `orvano-storage-uploads` for the bucket behind a `file` column. If the project is not linked or the SDK is not set up yet, start with `orvano-quickstart`.

## What every table has

Each table starts with four system columns you cannot change or drop. Do not add your own `id` or timestamps:

| Column | What it holds |
| --- | --- |
| `id` | A uuid primary key, a time ordered UUIDv7 made on insert |
| `created_at` | When the row was made |
| `updated_at` | When the row last changed, kept current by Orvano |
| `owner_id` | The app user who owns the row, or empty; the `owner` rule compares it with the caller |

Column types: `text`, `integer` (bigint), `decimal` (numeric, sent as a string so nothing rounds), `boolean`, `datetime` (timestamptz; default `"now"`), `json`, `enum` (one of its `values`, up to 100), `file` (a `fil_` ID in one named `bucket`) and `relation` (a uuid pointing at another table's `id`). A column is optional unless you set `required: true`; adding a required column to a table that holds rows needs a `default`.

Names are lowercase letters, digits and underscores, start with a letter, and are at most 63 characters. Orvano keeps the table names `tables`, `migrations`, `schema`, `transactions`, `types` and `sql`, the four system columns, and anything starting with `orvano_` or `pg_`.

Relations: a `relation` column names its target in `references` (another table, one made earlier in the same migration, or its own table) and `on_delete`: `restrict` (the default, the delete is refused while rows point at it), `cascade` (these rows go too) or `set_null` (not on a required column). Every relation column gets its own index. Name it `author_id` for a target `authors`: an expanded select then answers the row under `author`.

Indexes: `create_index` takes 1 to 8 `columns` and `unique`, and Orvano names it (`posts_title_idx`, or `posts_title_key` when unique). A `json` column cannot be indexed.

The operations are `create_table`, `rename_table`, `drop_table`, `add_column`, `rename_column`, `alter_column`, `drop_column`, `create_index`, `drop_index` and `set_rules`. They run in order, so one migration can create `authors`, then `posts` with a relation to it. Changing a column's type is not supported: add a new column instead.

## Plan, read, apply with MCP

1. Call `describe_schema` with the `database` you work in (or read `orvano://databases/<name>/schema`, `default` unless you chose another) for the real table and column names and the schema version.
2. Call `plan_migration` with the same `database` and your `operations`, and `dry_run: true` first if you are unsure. The answer is the plan: its `mig_` ID, the SQL, `warnings` and `confirm`. Nothing has changed yet.
3. Read every warning: `destructive` (a table or column and its data are dropped), `breaking` (a rename, enum values removed, or a rule that takes access away), `may_fail` (depends on the data, such as a unique index over duplicates), `locks` (the table is locked while it runs) and `exposes` (a rule opens rows to anyone). Tell the person about any `destructive`, `breaking` or `exposes` warning before you apply.
4. Call `apply_migration` with the `database` and the ID. A plan that drops something lists each dropped name in `confirm`; apply needs exactly that list back, or it answers `422` `db.confirmation_required` and nothing runs.
5. An agent never applies a drop itself, `admin` or not, and without `admin` it never applies a `set_rules` change. The answer is the plan, still planned, with a `pending_approval` (`apr_` ID). Send a `reason` so the person knows why, then poll `list_pending_approvals` until it is approved (the change ran), rejected (read the note) or voided (plan again). Never apply the same plan again yourself.
6. Call `describe_schema` to see the result, then `generate_types` and write its `content` to the file it names.

## Plan, read, apply with the CLI

Migration files live in `orvano/migrations/` and are applied in name order. Commit them: they are the schema's history.

```bash
orvano db migrate new add_posts
orvano db migrate status
orvano db migrate up --dry-run
orvano db migrate up --yes
```

`new` writes an empty file such as `orvano/migrations/20261208120000_add_posts.json`. Fill in the operations exactly as the API takes them:

```json
{
  "operations": [
    { "type": "create_table", "table": "authors" },
    {
      "type": "add_column",
      "table": "authors",
      "column": "name",
      "column_type": "text",
      "required": true
    },
    { "type": "create_table", "table": "posts" },
    {
      "type": "add_column",
      "table": "posts",
      "column": "title",
      "column_type": "text",
      "required": true
    },
    {
      "type": "add_column",
      "table": "posts",
      "column": "status",
      "column_type": "enum",
      "values": ["draft", "published"],
      "default": "draft"
    },
    {
      "type": "add_column",
      "table": "posts",
      "column": "author_id",
      "column_type": "relation",
      "references": "authors",
      "on_delete": "cascade"
    },
    {
      "type": "create_index",
      "table": "posts",
      "columns": ["status", "created_at"]
    }
  ]
}
```

`up` checks every pending file first, shows what it will do, then plans and applies each file in order. It stops at the first failure; the files before it stay applied. In a person's terminal it asks first. You run it without one, so it applies nothing without `--yes` (exit code `8`): show the person what the dry run prints, and add `--yes` once they agree. The commands use the database `default` unless you pass `--database <name>`.

A drop also needs each dropped name (a table, or table and column joined by a dot) named on the command line; without it `up` stops before applying anything (exit code `8`) and prints the exact command:

```bash
orvano db migrate up --yes --confirm old_posts --confirm users.nickname
```

With an agent token, `up` stops at a drop and leaves it on the console's Approvals page; pass `--reason` to say why. When someone applied a migration in the console that your folder lacks, `orvano db pull` writes it into `orvano/migrations/`.

## SDK calls

Generate the types after every applied migration and commit the file. Its first line names the schema version it was made from:

```bash
orvano types --lang ts --out src/orvano-types.ts
orvano types --lang dart --out lib/orvano_types.dart
orvano types --lang cs --out Data/OrvanoTypes.cs
```

`generate_types` (MCP, `lang` `ts`, `dart` or `cs`) answers the same file. Each table's row type takes the singular of its name: `posts` gives `Post`, `PostInsert` and `PostUpdate`.

Pass the generated `Database` type to the TypeScript client, and every table, column, value and select is checked as you write:

<!-- sample: typescript/typed-queries.ts -->
```ts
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
```

What to take from it:

- `createClient<Database>` makes `orvano.db.from` know every table. A literal select narrows each row; a misspelt column fails to compile.
- `insert`, `update`, `delete` and `find` act on one row by ID, never on a filter. `all` walks every page; `count` counts the matches.
- A table whose rules let a user create rows they may not read answers only the ID: `insert` throws `OrvanoRowHiddenError` with `ids`. Use `insertId` for such a table.

In Dart, `db.table` with the generated `Tables` builds each filter on a column, so a wrong op or value type does not compile:

<!-- sample: dart/typed_queries.dart -->
```dart
// Typed queries with the Dart SDK (spec 0036). orvano_types.dart beside this file is what
// `orvano types --lang dart --out lib/orvano_types.dart` writes for a project with posts and authors; run it again
// after every migration.
import 'package:orvano/orvano.dart';

import 'orvano_types.dart';

Future<void> typedQueries(Orvano orvano) async {
  // By name, on maps: the same filters, order and select as the Rows API.
  final maps = await orvano.db
      .from('posts')
      .select('id,title,author_id(name)')
      .eq('published', true)
      .order('created_at', desc: true)
      .limit(20)
      .get();
  for (final row in maps) {
    print('${row['title']} by ${row['author']}');
  }

  // Typed, through the generated file: each filter is built on a column, so a wrong op or value does not compile.
  final p = Tables.posts;
  final posts = await orvano.db
      .table(p)
      .where(p.published.eq(true))
      .where(p.status.inList([PostStatus.published, PostStatus.inReview]))
      .where(p.title.contains('hello'))
      .order(p.createdAt, desc: true)
      .expand(p.author)
      .limit(20)
      .get();
  for (final post in posts) {
    print('${post.title} by ${post.author?.name ?? 'nobody'}');
  }

  // Writes: PostInsert sends only what you give it; clear sends null for a nullable column.
  final created = await orvano.db
      .table(p)
      .insert(const PostInsert(title: 'Hello, types'));
  await orvano.db
      .table(p)
      .update(created.id, PostUpdate(views: 1, clear: {p.body}));
  print(await orvano.db.table(p).where(p.views.gte(1)).count());
  await orvano.db.table(p).delete(created.id);

  // A table you may create in but not read answers only the new row's ID.
  try {
    await orvano.db
        .table(Tables.authors)
        .insert(const AuthorInsert(name: 'Ada'));
  } on OrvanoRowHiddenException catch (hidden) {
    print('Created ${hidden.ids.join(', ')}, which you may not read.');
  }
}
```

Without generated types, `createClient` with no type argument still has `db.from` with any table and loose rows, and the row client takes plain strings for the table, `filter`, `sort` and `select`, exactly like the Rows API (`get_doc database/rows`).

For more, call `search_docs` with "typed queries" or read `get_doc database/tables-and-migrations` and `get_doc database/rows`.

## Common mistakes

- Writing raw SQL, or creating tables in the SQL console. Tables change only through `plan_migration` and `apply_migration`, or `orvano db migrate up`. The SQL console is read only.
- Adding your own `id`, `created_at`, `updated_at` or `owner_id` columns. They exist on every table and are set by Orvano.
- Applying without reading the warnings. `destructive`, `breaking` and `exposes` change what users see; tell the person first.
- Guessing the `confirm` list. Send back exactly the names the plan listed; a missing or extra name answers `422` `db.confirmation_required`.
- Applying a plan after another migration landed: `409` `db.plan_stale`. Plan again. A plan also expires after 24 hours (`409` `db.migration_expired`).
- Retrying an apply that agent rules sent for approval, or working around it. A `pending_approval` answer means a person decides; poll `list_pending_approvals`.
- Adding a required column without a `default` to a table that holds rows: the apply fails with `422` `db.migration_failed` and everything rolls back. Fix the data or the operation and apply the same plan again.
- Forgetting rules on a new table. It answers nobody but server keys and members until a `set_rules` operation opens it, and an app user sees `404` `db.table_not_found`.
- Sending a `decimal` as a number, or `null` as a filter value. Send decimals as strings, and use `isNull` for empty values.
- Leaving the generated types file stale after a migration. Regenerate it and fix what no longer compiles.

## Before you finish

- [ ] The migration was planned, its warnings read and reported to the person, and it is applied or waits for an approval you told them about.
- [ ] Every new table has rules set (see `orvano-permissions`), so the app's users can reach what they should and nothing more.
- [ ] The migration files in `orvano/migrations/` are committed when the project uses the CLI.
- [ ] Types were regenerated with `orvano types` or `generate_types` after the last applied migration, and the app compiles against them.
- [ ] No server key (`ork_`), agent token (`ora_`) or secret is in app code or committed files.
- [ ] The app builds and its own tests pass.
