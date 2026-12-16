import assert from "node:assert/strict";
import { test } from "node:test";

import { createDb } from "../../src/core/db/db.ts";
import { encodeDate, encodeValue } from "../../src/core/db/encode.ts";
import { OrvanoApiError, OrvanoRowHiddenError } from "../../src/core/errors.ts";
import { RowService } from "../../src/generated/client/services/row.ts";
import { FakeTransport, type SeenCall } from "../fake-transport.ts";
import type { Database } from "../types/orvano-types.ts";

function db(...answers: unknown[]) {
  const transport = new FakeTransport(...answers);
  return { transport, db: createDb<Database>(new RowService(transport)) };
}

function notFound(): OrvanoApiError {
  return new OrvanoApiError({
    status: 404,
    code: "db.row_not_found",
    title: "Not found",
    detail: "No row.",
    hint: "",
    docsUrl: null,
    requestId: null,
    errors: [],
    retryAfter: null,
    operation: "row.get",
  });
}

test("a chained query sends one filter, sort, select, limit and cursor", async () => {
  const { transport, db: orvano } = db({ data: [], next_cursor: null });

  await orvano
    .from("posts")
    .select("id, title,\n author_id(name)")
    .eq("published", true)
    .gt("views", 10)
    .in("status", ["draft", "in review"])
    .contains("title", 'say "hi", (now)')
    .isNull("body", false)
    .order("created_at", { desc: true })
    .order("title")
    .limit(20)
    .cursor("c1");

  const { call } = transport.only;
  assert.equal(call.operation, "row.list");
  assert.equal(call.path, "/v1/db/default/posts");
  assert.deepEqual(call.query, {
    filter:
      'published.eq.true,views.gt.10,status.in.("draft","in review"),title.contains."say \\"hi\\", (now)",body.is_null.false',
    sort: "-created_at,title",
    select: "id,title,author_id(name)",
    limit: 20,
    cursor: "c1",
  });
});

test("a builder is immutable: each step answers a new query", () => {
  const { db: orvano } = db();
  const base = orvano.from("posts");
  const filtered = base.eq("published", true);

  assert.notEqual(base, filtered);
  assert.deepEqual(base.toParams(), {});
  assert.deepEqual(filtered.toParams(), { filter: "published.eq.true" });
});

test("values encode by the rules of AC-14", () => {
  assert.equal(encodeValue("12"), '"12"');
  assert.equal(encodeValue("a\\b"), '"a\\\\b"');
  assert.equal(encodeValue(12), "12");
  assert.equal(encodeValue(-3), "-3");
  assert.equal(encodeValue(9007199254740993n), "9007199254740993");
  assert.equal(encodeValue(false), "false");
  assert.equal(
    encodeValue(new Date(Date.UTC(2026, 0, 2, 3, 4, 5, 67))),
    '"2026-01-02T03:04:05.067000Z"',
  );
  const early = new Date(0);
  early.setUTCFullYear(5);
  assert.equal(encodeDate(early).slice(0, 4), "0005");
  const late = new Date(0);
  late.setUTCFullYear(10000);
  assert.throws(() => encodeDate(late), /0001 to 9999/);
  assert.throws(() => encodeValue(1.5), TypeError);
  assert.throws(() => encodeValue(Number.NaN), TypeError);
  assert.throws(() => encodeValue(null), /isNull/);
  assert.throws(() => encodeValue(new Date("nope")), TypeError);
  assert.throws(() => encodeValue({}), TypeError);
});

test("in refuses an empty list", () => {
  const { db: orvano } = db();
  assert.throws(() => orvano.from("posts").in("status", []), /at least one/);
});

test("all walks every page and keeps the query", async () => {
  const { transport, db: orvano } = db(
    { data: [{ id: "a" }], next_cursor: "c1" },
    { data: [{ id: "b" }], next_cursor: null },
  );

  const ids: string[] = [];
  for await (const row of orvano
    .from("posts")
    .eq("published", true)
    .limit(1)
    .all()) {
    ids.push(row.id);
  }

  assert.deepEqual(ids, ["a", "b"]);
  assert.deepEqual(
    transport.calls.map((seen) => seen.call.query),
    [
      {
        filter: "published.eq.true",
        sort: undefined,
        select: undefined,
        limit: 1,
        cursor: undefined,
      },
      {
        filter: "published.eq.true",
        sort: undefined,
        select: undefined,
        limit: 1,
        cursor: "c1",
      },
    ],
  );
});

test("count sends only the filter and answers the number", async () => {
  const { transport, db: orvano } = db({ count: 7 });

  const count = await orvano
    .from("posts")
    .eq("published", true)
    .order("title")
    .limit(5)
    .count();

  assert.equal(count, 7);
  assert.equal(transport.only.call.path, "/v1/db/default/posts/count");
  assert.deepEqual(transport.only.call.query, { filter: "published.eq.true" });
});

test("find answers the row, or null for db.row_not_found", async () => {
  const { transport, db: orvano } = db({ id: "r1", title: "Hi" }, notFound());
  const posts = orvano.from("posts").select("id,title");

  assert.deepEqual(await posts.find("r1"), { id: "r1", title: "Hi" });
  assert.equal(await posts.find("r2"), null);
  assert.equal(transport.calls[0]!.call.path, "/v1/db/default/posts/r1");
  assert.deepEqual(transport.calls[0]!.call.query, { select: "id,title" });
});

test("insert, update and delete call the row service with the select and options", async () => {
  const { transport, db: orvano } = db(
    { id: "r1", title: "Hi" },
    { id: "r1", title: "Bye" },
    undefined,
  );
  const posts = orvano.from("posts").select("id,title");

  await posts.insert({ title: "Hi" }, { idempotencyKey: "k1" });
  await posts.update("r1", { title: "Bye" });
  await orvano.from("posts").delete("r1");

  const [create, update, remove] = transport.calls as [
    SeenCall,
    SeenCall,
    SeenCall,
  ];
  assert.equal(create.call.operation, "row.create");
  assert.deepEqual(create.call.body, { title: "Hi" });
  assert.deepEqual(create.call.query, { select: "id,title" });
  assert.deepEqual(create.options, { idempotencyKey: "k1" });
  assert.equal(update.call.operation, "row.update");
  assert.equal(update.call.path, "/v1/db/default/posts/r1");
  assert.equal(remove.call.operation, "row.delete");
});

test("insert throws OrvanoRowHiddenError when only the id comes back", async () => {
  const { db: orvano } = db({ id: "r9" });

  await assert.rejects(orvano.from("posts").insert({ title: "x" }), (error) => {
    assert.ok(error instanceof OrvanoRowHiddenError);
    assert.equal(error.code, "sdk.row_hidden");
    assert.deepEqual(error.ids, ["r9"]);
    return true;
  });
});

test("a select of id alone is not a hidden row", async () => {
  const { db: orvano } = db({ id: "r9" });
  assert.deepEqual(
    await orvano.from("posts").select("id").insert({ title: "x" }),
    {
      id: "r9",
    },
  );
});

test("insertMany answers rows in order and reports hidden ones", async () => {
  const { transport, db: orvano } = db(
    {
      data: [
        { id: "a", title: "A" },
        { id: "b", title: "B" },
      ],
    },
    { data: [{ id: "c", title: "C" }, { id: "d" }] },
  );
  const posts = orvano.from("posts");

  const rows = await posts.insertMany([{ title: "A" }, { title: "B" }]);
  assert.deepEqual(
    rows.map((row) => row.id),
    ["a", "b"],
  );
  assert.deepEqual(transport.calls[0]!.call.body, {
    rows: [{ title: "A" }, { title: "B" }],
  });

  await assert.rejects(
    posts.insertMany([{ title: "C" }, { title: "D" }]),
    (error) => {
      assert.ok(error instanceof OrvanoRowHiddenError);
      assert.deepEqual(error.ids, ["c", "d"]);
      assert.deepEqual(error.results[1], { id: "d" });
      return true;
    },
  );
});

test("insertId selects only the id", async () => {
  const { transport, db: orvano } = db({ id: "r5" });

  assert.equal(
    await orvano.from("posts").select("*").insertId({ title: "x" }),
    "r5",
  );
  assert.deepEqual(transport.only.call.query, { select: "id" });
});

test("writes refuse a builder holding filters, an order, a limit or a cursor", async () => {
  const { transport, db: orvano } = db();
  const posts = orvano.from("posts");

  await assert.rejects(
    posts.eq("title", "x").insert({ title: "x" }),
    TypeError,
  );
  await assert.rejects(posts.order("title").update("r1", {}), TypeError);
  await assert.rejects(posts.limit(1).delete("r1"), TypeError);
  await assert.rejects(posts.cursor("c").insertMany([]), TypeError);
  await assert.rejects(
    posts.isNull("body").insertId({ title: "x" }),
    TypeError,
  );
  assert.equal(transport.calls.length, 0);
});

test("a loose client queries any table", async () => {
  const transport = new FakeTransport({ data: [], next_cursor: null });
  const loose = createDb(new RowService(transport));

  await loose.from("anything").eq("n", 1).select("a,b");
  assert.deepEqual(transport.only.call.query, {
    filter: "n.eq.1",
    sort: undefined,
    select: "a,b",
    limit: undefined,
    cursor: undefined,
  });
});

// Spec 0094, AC-25: from() is the default database; database(name) picks another one.
test("database(name) queries that database and refuses a bad name", async () => {
  const { transport, db: orvano } = db(
    { data: [], next_cursor: null },
    { count: 2 },
  );

  await orvano.database("analytics").from<{ id: string }>("events").limit(5);
  assert.equal(transport.calls[0]!.call.path, "/v1/db/analytics/events");
  assert.equal(
    await orvano.database("default").from<{ id: string }>("events").count(),
    2,
  );
  assert.equal(transport.calls[1]!.call.path, "/v1/db/default/events/count");
  assert.equal(orvano.name, "default");
  assert.equal(orvano.database("analytics").name, "analytics");
  assert.throws(() => orvano.database("Analytics"), TypeError);
  assert.throws(() => orvano.database("a".repeat(33)), TypeError);
});
