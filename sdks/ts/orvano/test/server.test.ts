import assert from "node:assert/strict";
import { test } from "node:test";

import {
  createServerServices,
  WidgetServerDryRun,
} from "./fixture/generated/server/index.ts";
import type { WidgetId } from "./fixture/generated/server/index.ts";
import { FakeTransport } from "./fake-transport.ts";

const widgetId: WidgetId = "wdg_01hzy0000000000000000000a";

test("a server service has the client methods and its own", async () => {
  const transport = new FakeTransport({}, undefined);
  const { widget } = createServerServices(transport);

  await widget.get(widgetId);
  await widget.delete(widgetId, { idempotencyKey: "key-1" });

  assert.deepEqual(
    transport.calls.map((c) => c.call.operation),
    ["widget.get", "widget.delete"],
  );
  assert.equal(transport.calls[1]!.call.method, "DELETE");
  assert.equal(transport.calls[1]!.call.idempotent, true);
});

test("the server dry run view holds the client dry runs and its own", async () => {
  const transport = new FakeTransport({}, {});
  const { widget } = createServerServices(transport);

  assert.ok(widget.dryRun instanceof WidgetServerDryRun);
  await widget.dryRun.create({
    name: "w",
    dimensions: { width: 1, height: 2, in: "cm" },
  });
  await widget.dryRun.delete(widgetId);

  assert.deepEqual(
    transport.calls.map((c) => [
      c.call.operation,
      c.call.dryRun,
      c.call.idempotent,
    ]),
    [
      ["widget.create", true, false],
      ["widget.delete", true, false],
    ],
  );
});

test("a secret answer and an optional project are flagged", async () => {
  const transport = new FakeTransport({}, {});
  const { gadget } = createServerServices(transport);

  await gadget.reveal("gdg_1");
  await gadget.get("gdg_1");

  assert.equal(transport.calls[0]!.call.secretResponse, true);
  assert.equal(transport.calls[0]!.call.path, "/v1/gadgets/gdg_1/reveal");
  assert.equal(transport.calls[1]!.call.projectScope, "optional");
  assert.equal(transport.calls[1]!.call.project, undefined);
});
