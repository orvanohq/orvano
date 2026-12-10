import assert from "node:assert/strict";
import { test } from "node:test";

import { createClientServices } from "./fixture/generated/client/index.ts";
import type { Widget, WidgetId } from "./fixture/generated/client/index.ts";
import { FakeTransport } from "./fake-transport.ts";

const widgetId: WidgetId = "wdg_01hzy0000000000000000000a";

function widget(name: string): Widget {
  return { name } as Widget;
}

test("a list sends its query by wire name and leaves out what is missing", async () => {
  const transport = new FakeTransport({ data: [], next_cursor: null });
  const { widget: service } = createClientServices(transport);

  await service.list({
    color: "light_blue",
    include_archived: false,
    limit: 20,
  });

  assert.deepEqual(transport.only.call, {
    operation: "widget.list",
    method: "GET",
    path: "/v1/widgets",
    query: {
      color: "light_blue",
      created_after: undefined,
      include_archived: false,
      owner_id: undefined,
      limit: 20,
      cursor: undefined,
    },
    authenticated: true,
    projectScope: "none",
    idempotent: false,
    dryRun: false,
    secretResponse: false,
  });
});

test("a create sends the body and passes the idempotency key on", async () => {
  const transport = new FakeTransport(widget("w"));
  const { widget: service } = createClientServices(transport);
  const body = {
    name: "w",
    dimensions: { width: 1, height: 2, in: "cm" as const },
  };

  const answer = await service.create(body, { idempotencyKey: "key-1" });

  assert.deepEqual(answer, widget("w"));
  assert.equal(transport.only.call.operation, "widget.create");
  assert.equal(transport.only.call.method, "POST");
  assert.equal(transport.only.call.body, body);
  assert.equal(transport.only.call.idempotent, true);
  assert.equal(transport.only.call.dryRun, false);
  assert.deepEqual(transport.only.options, { idempotencyKey: "key-1" });
});

test("a nested path encodes every ID in order", async () => {
  const transport = new FakeTransport({});
  const { widget: service } = createClientServices(transport);

  await service.getPart(widgetId, "part/1 ?");

  assert.equal(
    transport.only.call.path,
    `/v1/widgets/${widgetId}/parts/part%2F1%20%3F`,
  );
  assert.equal(transport.only.call.operation, "widget.get_part");
});

test("a patch with nothing set sends an empty body", async () => {
  const transport = new FakeTransport(widget("w"));
  const { widget: service } = createClientServices(transport);

  await service.update(widgetId);

  assert.deepEqual(transport.only.call.body, {});
  assert.equal(transport.only.call.method, "PATCH");
});

test("an operation header goes under its exact name and an optional one is left out", async () => {
  const transport = new FakeTransport({}, {});
  const { gauge } = createClientServices(transport);

  await gauge.read({ gauge_token: "tok" });
  await gauge.read({ gauge_token: "tok", x_trace: 7 });

  assert.deepEqual(transport.calls[0]!.call.headers, {
    "Orvano-Gauge-Token": "tok",
  });
  assert.deepEqual(transport.calls[1]!.call.headers, {
    "Orvano-Gauge-Token": "tok",
    "X-Trace": "7",
  });
});

test("an anonymous call says so", async () => {
  const transport = new FakeTransport({});
  const { gauge } = createClientServices(transport);

  await gauge.read({ gauge_token: "tok" });

  assert.equal(transport.only.call.authenticated, false);
  assert.equal(transport.only.call.projectScope, "none");
});

test("the walker yields every item in order and stops at a null cursor", async () => {
  const transport = new FakeTransport(
    { data: [widget("a"), widget("b")], next_cursor: "c1" },
    { data: [widget("c")], next_cursor: "c2" },
    { data: [], next_cursor: null },
    { data: [widget("never")], next_cursor: null },
  );
  const { widget: service } = createClientServices(transport);

  const names: string[] = [];
  for await (const item of service.listAll({ limit: 2 })) {
    names.push(item.name);
  }

  assert.deepEqual(names, ["a", "b", "c"]);
  assert.deepEqual(
    transport.calls.map((c) => c.call.query?.["cursor"]),
    [undefined, "c1", "c2"],
  );
  assert.ok(transport.calls.every((c) => c.call.query?.["limit"] === 2));
});

test("the walker passes an error from a page to the caller", async () => {
  const failure = new Error("page two failed");
  const transport = new FakeTransport(
    { data: [widget("a")], next_cursor: "c1" },
    failure,
  );
  const { widget: service } = createClientServices(transport);

  const names: string[] = [];
  await assert.rejects(async () => {
    for await (const item of service.listAll()) {
      names.push(item.name);
    }
  }, failure);
  assert.deepEqual(names, ["a"]);
});

test("a dry run sets dryRun, is not idempotent and takes no idempotency key", async () => {
  const transport = new FakeTransport({
    dry_run: true,
    status: 201,
    result: {},
    effects: {},
  });
  const { widget: service } = createClientServices(transport);

  await service.dryRun.create({
    name: "w",
    dimensions: { width: 1, height: 2, in: "cm" },
  });

  assert.equal(transport.only.call.dryRun, true);
  assert.equal(transport.only.call.idempotent, false);
  assert.equal(transport.only.options, undefined);
});

test("a form operation sends its body as form parts, and a download asks for bytes (spec 0041)", async () => {
  const bytes = new Blob(["png"]);
  const transport = new FakeTransport(widget("w"), bytes);
  const { widget: service } = createClientServices(transport);
  const body = {
    picture: new Blob(["png"], { type: "image/png" }),
    caption: "front",
    dimensions: { width: 1, height: 2 },
  };

  await service.attachPicture(widgetId, body, { idempotencyKey: "key-1" });
  const answer = await service.getPicture(widgetId);

  const [attach, download] = transport.calls;
  assert.equal(attach!.call.operation, "widget.attach_picture");
  assert.equal(attach!.call.method, "POST");
  assert.equal(attach!.call.form, body);
  assert.equal(attach!.call.body, undefined);
  assert.equal(attach!.call.idempotent, true);
  assert.deepEqual(attach!.options, { idempotencyKey: "key-1" });
  assert.equal(download!.call.operation, "widget.get_picture");
  assert.equal(download!.call.answer, "binary");
  assert.equal(answer, bytes);
});
