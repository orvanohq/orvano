import assert from "node:assert/strict";
import { test } from "node:test";

import type { ApiCall, Transport, WriteOptions } from "orvano";

import { createManagementServices } from "./fixture/generated/index.ts";
import type { Gizmo, ProjectId } from "./fixture/generated/index.ts";

const project: ProjectId = "prj_01hzy0000000000000000000a";

/** Records every call and answers from a queue (spec 0015, AC-18). */
class FakeTransport implements Transport {
  readonly calls: { call: ApiCall; options: WriteOptions | undefined }[] = [];
  readonly #answers: unknown[];

  constructor(...answers: unknown[]) {
    this.#answers = answers;
  }

  request<T>(call: ApiCall, options?: WriteOptions): Promise<T> {
    this.calls.push({ call, options });
    return Promise.resolve(this.#answers.shift() as T);
  }
}

function gizmo(label: string): Gizmo {
  return { id: `gzm_${label}`, project_id: project, label };
}

test("a project call carries the project from the options", async () => {
  const transport = new FakeTransport({ data: [], next_cursor: null });
  const { gizmo: service } = createManagementServices(transport);

  await service.list({ limit: 5 }, { project });

  assert.deepEqual(transport.calls[0]!.call, {
    operation: "gizmo.list",
    method: "GET",
    path: "/v1/gizmos",
    query: { limit: 5, cursor: undefined },
    authenticated: true,
    projectScope: "required",
    project,
    idempotent: false,
    dryRun: false,
    secretResponse: false,
  });
});

test("an optional project may be left out", async () => {
  const transport = new FakeTransport({});
  const { gizmo: service } = createManagementServices(transport);

  await service.getSprocket("gzm_1");

  assert.equal(transport.calls[0]!.call.projectScope, "optional");
  assert.equal(transport.calls[0]!.call.project, undefined);
});

test("the walker keeps the project on every page", async () => {
  const transport = new FakeTransport(
    { data: [gizmo("a")], next_cursor: "c1" },
    { data: [gizmo("b")], next_cursor: null },
  );
  const { gizmo: service } = createManagementServices(transport);

  const names: string[] = [];
  for await (const item of service.listAll({}, { project })) {
    names.push(item.label);
  }

  assert.deepEqual(names, ["a", "b"]);
  assert.deepEqual(
    transport.calls.map((c) => [c.call.project, c.call.query?.["cursor"]]),
    [
      [project, undefined],
      [project, "c1"],
    ],
  );
});

test("a secret create and its dry run", async () => {
  const transport = new FakeTransport(gizmo("g"), {});
  const { gizmo: service } = createManagementServices(transport);

  await service.create({ label: "g" }, { project, idempotencyKey: "key-1" });
  await service.dryRun.create({ label: "g" }, { project });

  assert.deepEqual(
    transport.calls.map((c) => [
      c.call.secretResponse,
      c.call.idempotent,
      c.call.dryRun,
    ]),
    [
      [true, true, false],
      [true, false, true],
    ],
  );
  assert.deepEqual(transport.calls[0]!.options, {
    project,
    idempotencyKey: "key-1",
  });
});

test("the options type refuses a missing project (checked by typecheck)", () => {
  const { gizmo: service } = createManagementServices(new FakeTransport());
  // The arrow is never called: only the compiler reads it.
  const unused = () => {
    // @ts-expect-error A project call needs options with project.
    void service.list({});
    // @ts-expect-error A project call needs project in its options.
    void service.create({ label: "g" }, {});
    const body = { label: "g" };
    // @ts-expect-error A dry run takes no idempotency key.
    void service.dryRun.create(body, { project, idempotencyKey: "k" });
  };
  assert.equal(typeof unused, "function");
});
