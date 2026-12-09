import assert from "node:assert/strict";
import { test } from "node:test";

import { createAdminClient } from "../../src/server.ts";
import { FakeFetch, json, project, tokens, url } from "./fake-fetch.ts";

const apiKey = "orv_sk_test_secret";

test("the admin client answers every server service and sends the key as a bearer token", async () => {
  const fake = new FakeFetch(json(201, tokens()), json(200, { keys: [] }));
  const admin = createAdminClient({ url, project, apiKey, fetch: fake.fetch });
  for (const name of ["apiKey", "auth", "contract", "user"]) {
    assert.ok(name in admin, name);
  }
  assert.ok(!("session" in admin));

  await admin.user.createSession("usr_1", {});
  assert.equal(fake.requests[0]!.headers["authorization"], `Bearer ${apiKey}`);
  assert.equal(fake.requests[0]!.headers["orvano-project"], project);
  // An anonymous call carries no key.
  await admin.auth.getJwks(project);
  assert.equal(fake.requests[1]!.headers["authorization"], undefined);
});

test("the admin client checks its options", () => {
  assert.throws(
    () => createAdminClient({ url, project, apiKey: " " }),
    /apiKey/,
  );
  assert.throws(
    () => createAdminClient({ url, project: "x", apiKey }),
    /project/,
  );
  assert.throws(
    () => createAdminClient({ url: "nope", project, apiKey }),
    /url/,
  );
});

test("the admin client takes an agent token instead of a key", async () => {
  const agentToken = `ora_${"a".repeat(48)}`;
  const fake = new FakeFetch(json(204, undefined));
  const admin = createAdminClient({
    url,
    project,
    agentToken,
    fetch: fake.fetch,
  });
  assert.ok("agentToken" in admin);
  await admin.agentToken.revokeCurrent();
  assert.equal(
    fake.requests[0]!.headers["authorization"],
    `Bearer ${agentToken}`,
  );
  assert.equal(fake.requests[0]!.headers["orvano-project"], project);
});

test("the admin client takes exactly one credential and checks the agent token form without repeating it", () => {
  const agentToken = `ora_${"a".repeat(48)}`;
  assert.throws(
    // @ts-expect-error both credentials at once
    () => createAdminClient({ url, project, apiKey, agentToken }),
    /exactly one/,
  );
  assert.throws(
    // @ts-expect-error no credential
    () => createAdminClient({ url, project }),
    /exactly one/,
  );
  const wrong = "orl_secretvalue";
  assert.throws(
    () => createAdminClient({ url, project, agentToken: wrong }),
    (error: unknown) =>
      error instanceof TypeError &&
      error.message ===
        "The agentToken option must be an agent token (ora_…)." &&
      !error.message.includes(wrong),
  );
});

test("createAdminClient throws in React Native", () => {
  Object.defineProperty(globalThis, "navigator", {
    configurable: true,
    value: { product: "ReactNative" },
  });
  try {
    assert.throws(
      () => createAdminClient({ url, project, apiKey }),
      /never belong/,
    );
  } finally {
    Reflect.deleteProperty(globalThis, "navigator");
  }
});
