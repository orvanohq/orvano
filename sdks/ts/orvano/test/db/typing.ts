// Type tests for the builder (spec 0036, AC-10): `pnpm typecheck` compiles this file, so every `@ts-expect-error`
// line must fail to compile and every `expect` must hold. Nothing here runs, so its values exist only for their types.
/* eslint-disable @typescript-eslint/no-unused-vars, @typescript-eslint/no-unnecessary-type-parameters */

import type { DbClient, Page } from "../../src/index.ts";
import type {
  Author,
  Database,
  Post,
  PostStatus,
} from "../types/orvano-types.ts";

type Equal<A, B> =
  (<T>() => T extends A ? 1 : 2) extends <T>() => T extends B ? 1 : 2
    ? true
    : false;
const expect = <T extends true>(): T | undefined => undefined;

type Wide = {
  tables: {
    wide: {
      row: {
        c1: string;
        c2: string;
        c3: string;
        c4: string;
        c5: string;
        c6: string;
        c7: string;
        c8: string;
        c9: string;
        c10: string;
        c11: string;
        c12: string;
        c13: string;
        c14: string;
        c15: string;
        c16: string;
        c17: string;
        c18: string;
        c19: string;
        c20: string;
        c21: string;
        c22: string;
        c23: string;
        c24: string;
        c25: string;
        c26: string;
        c27: string;
        c28: string;
        c29: string;
        c30: string;
        c31: string;
        c32: string;
        c33: string;
        c34: string;
        c35: string;
        c36: string;
        c37: string;
        c38: string;
        c39: string;
        c40: string;
        c41: string;
        c42: string;
        c43: string;
        c44: string;
        c45: string;
        c46: string;
        c47: string;
        c48: string;
        c49: string;
        c50: string;
        c51: string;
        c52: string;
        c53: string;
        c54: string;
        c55: string;
        c56: string;
        c57: string;
        c58: string;
        c59: string;
        c60: string;
      };
      insert: Record<string, never>;
      update: Record<string, never>;
      columns: {
        c1: "text";
        c2: "text";
        c3: "text";
        c4: "text";
        c5: "text";
        c6: "text";
        c7: "text";
        c8: "text";
        c9: "text";
        c10: "text";
        c11: "text";
        c12: "text";
        c13: "text";
        c14: "text";
        c15: "text";
        c16: "text";
        c17: "text";
        c18: "text";
        c19: "text";
        c20: "text";
        c21: "text";
        c22: "text";
        c23: "text";
        c24: "text";
        c25: "text";
        c26: "text";
        c27: "text";
        c28: "text";
        c29: "text";
        c30: "text";
        c31: "text";
        c32: "text";
        c33: "text";
        c34: "text";
        c35: "text";
        c36: "text";
        c37: "text";
        c38: "text";
        c39: "text";
        c40: "text";
        c41: "text";
        c42: "text";
        c43: "text";
        c44: "text";
        c45: "text";
        c46: "text";
        c47: "text";
        c48: "text";
        c49: "text";
        c50: "text";
        c51: "text";
        c52: "text";
        c53: "text";
        c54: "text";
        c55: "text";
        c56: "text";
        c57: "text";
        c58: "text";
        c59: "text";
        c60: "text";
      };
      relations: Record<string, never>;
    };
  };
};

export async function typing(
  db: DbClient<Database>,
  loose: DbClient,
  wideDb: DbClient<Wide>,
): Promise<void> {
  const posts = db.from("posts");

  // ---- tables -----------------------------------------------------------------------------------------------------
  // @ts-expect-error: not a table of the Database
  db.from("nope");

  // ---- ops by kind ------------------------------------------------------------------------------------------------
  posts.eq("title", "Hi").eq("published", true).eq("views", 3).eq("views", 3n);
  posts.eq("status", "draft").eq("price", "9.50").eq("author_id", "r1");
  posts.eq("owner_id", "usr_1").eq("id", "x").eq("cover", "f");
  posts
    .eq("published_at", new Date())
    .eq("published_at", "2026-01-01T00:00:00.000000Z");
  posts
    .neq("title", "x")
    .in("status", ["draft", "published"])
    .in("views", [1, 2]);
  posts
    .gt("views", 1)
    .gte("published_at", new Date())
    .lt("price", "2")
    .lte("title", "m");
  posts.gt("status", "draft").gt("id", "x").gt("author_id", "y");
  posts.contains("title", "he").contains("class", "x");
  posts.isNull("meta").isNull("body", false).isNull("owner_id");
  posts
    .order("created_at", { desc: true })
    .order("published")
    .order("owner_id");
  // @ts-expect-error: eq on json
  posts.eq("meta", "x");
  // @ts-expect-error: in on json
  posts.in("meta", ["x"]);
  // @ts-expect-error: gt on boolean
  posts.gt("published", true);
  // @ts-expect-error: gt on owner_id
  posts.gt("owner_id", "usr_1");
  // @ts-expect-error: gt on json
  posts.gt("meta", "x");
  // @ts-expect-error: gt on a file column (spec 0051: a file ID has no order)
  posts.gt("cover", "fil_1");
  // @ts-expect-error: contains on a non text column
  posts.contains("views", "1");
  // @ts-expect-error: contains on an enum
  posts.contains("status", "dr");
  // @ts-expect-error: order on json
  posts.order("meta");
  // @ts-expect-error: unknown column
  posts.eq("titel", "x");
  // @ts-expect-error: unknown column in isNull
  posts.isNull("nope");

  // ---- values by kind ---------------------------------------------------------------------------------------------
  // @ts-expect-error: a number for text
  posts.eq("title", 1);
  // @ts-expect-error: a string for integer
  posts.eq("views", "1");
  // @ts-expect-error: a string for boolean
  posts.eq("published", "true");
  // @ts-expect-error: not a value of the enum
  posts.eq("status", "archived");
  // @ts-expect-error: null is never a value
  posts.eq("body", null);
  // @ts-expect-error: a number for decimal
  posts.eq("price", 9.5);
  // @ts-expect-error: a Date for text
  posts.eq("title", new Date());
  // @ts-expect-error: wrong value in a list
  posts.in("status", ["draft", "gone"]);

  // ---- select narrowing -------------------------------------------------------------------------------------------
  expect<Equal<Awaited<typeof posts>, Page<Post>>>();
  const all = await posts.select("*");
  expect<Equal<(typeof all.data)[number], Post>>();
  const some = await posts.select("id, title");
  expect<Equal<(typeof some.data)[number], { id: string; title: string }>>();
  const expanded = await posts.select("id,title,author_id(name)");
  expect<
    Equal<
      (typeof expanded.data)[number],
      { id: string; title: string; author: { name: string } | null }
    >
  >();
  const keyed = await posts.select(
    "title,writer:author_id(*),up:parent_id(title)",
  );
  expect<
    Equal<
      (typeof keyed.data)[number],
      { title: string; writer: Author | null; up: { title: string } | null }
    >
  >();
  const starred = await posts.select("*,author_id(name)");
  expect<
    Equal<
      (typeof starred.data)[number],
      Post & { author: { name: string } | null } extends infer X
        ? { [K in keyof X]: X[K] }
        : never
    >
  >();
  const kept = await posts.select("author_id,author:author_id(id)");
  expect<Equal<(typeof kept.data)[number]["author_id"], string | null>>();
  const dynamic: string = "id";
  const loosely = await posts.select(dynamic);
  expect<Equal<(typeof loosely.data)[number], Record<string, unknown>>>();
  const enumValue: PostStatus = "draft";
  posts.eq("status", enumValue);

  // @ts-expect-error: a field answered twice
  posts.select("*,title");
  // @ts-expect-error: a key equal to a selected column
  posts.select("title,title:author_id(name)");
  // @ts-expect-error: a key equal to a column under *
  posts.select("*,title:author_id(name)");
  // @ts-expect-error: two equal keys
  posts.select("a:author_id(name),a:parent_id(title)");
  // @ts-expect-error: unknown column
  posts.select("id,titel");
  // @ts-expect-error: expansion of a non relation column
  posts.select("title(name)");
  // @ts-expect-error: unknown field of the target
  posts.select("author_id(nope)");
  // @ts-expect-error: an empty field list
  posts.select("author_id()");
  // @ts-expect-error: an empty select
  posts.select("");
  // @ts-expect-error: two commas
  posts.select("id,,title");
  const eleven =
    "a1:author_id(*),a2:author_id(*),a3:author_id(*),a4:author_id(*),a5:author_id(*),a6:author_id(*),a7:author_id(*),a8:author_id(*),a9:author_id(*),a10:author_id(*),a11:author_id(*)" as const;
  // @ts-expect-error: more than 10 expansions
  posts.select(eleven);
  posts.select(
    "a1:author_id(*),a2:author_id(*),a3:author_id(*),a4:author_id(*),a5:author_id(*),a6:author_id(*),a7:author_id(*),a8:author_id(*),a9:author_id(*),a10:author_id(*)",
  );

  // A 60 column select still narrows.
  const wide = await wideDb
    .from("wide")
    .select(
      "c1,c2,c3,c4,c5,c6,c7,c8,c9,c10,c11,c12,c13,c14,c15,c16,c17,c18,c19,c20,c21,c22,c23,c24,c25,c26,c27,c28,c29,c30,c31,c32,c33,c34,c35,c36,c37,c38,c39,c40,c41,c42,c43,c44,c45,c46,c47,c48,c49,c50,c51,c52,c53,c54,c55,c56,c57,c58,c59,c60",
    );
  expect<
    Equal<keyof (typeof wide.data)[number], keyof Wide["tables"]["wide"]["row"]>
  >();

  // ---- writes -----------------------------------------------------------------------------------------------------
  const made = await posts.insert({ title: "Hi" });
  expect<Equal<typeof made, Post>>();
  // @ts-expect-error: title is required
  await posts.insert({ body: "x" });
  // @ts-expect-error: id is not insertable
  await posts.insert({ title: "x", id: "y" });
  await posts.update("r1", { body: null, status: "published" });
  // @ts-expect-error: title cannot be null
  await posts.update("r1", { title: null });
  const shaped = await posts.select("id,title").update("r1", { title: "x" });
  expect<Equal<typeof shaped, { id: string; title: string }>>();
  const found = await posts.find("r1");
  expect<Equal<typeof found, Post | null>>();
  const id = await posts.insertId({ title: "x" });
  expect<Equal<typeof id, string>>();
  const count = await posts.eq("published", true).count();
  expect<Equal<typeof count, number>>();
  for await (const row of posts.all()) {
    expect<Equal<typeof row, Post>>();
  }

  // ---- untyped and from<Post> -------------------------------------------------------------------------------------
  const anything = await loose
    .from("whatever")
    .eq("any", 1)
    .gt("x", new Date())
    .contains("y", "z")
    .select("a,b(c)");
  expect<Equal<(typeof anything.data)[number], Record<string, unknown>>>();
  const asPost = await loose
    .from<Post>("posts")
    .eq("views", "loose values")
    .select("title");
  expect<Equal<(typeof asPost.data)[number], Post>>();
  // @ts-expect-error: from<Post> checks column names
  loose.from<Post>("posts").eq("nope", 1);
}
