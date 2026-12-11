import assert from "node:assert/strict";
import { test } from "node:test";

import { createClient } from "../../src/index.ts";
import { FakeFetch, project } from "./fake-fetch.ts";

test("publicFileUrl builds a public bucket's plain link and sends nothing (spec 0043)", () => {
  const fake = new FakeFetch();
  const client = createClient({
    url: "https://orvano.example.com/",
    project,
    fetch: fake.fetch,
    storage: null,
  });

  assert.equal(
    client.publicFileUrl("photos", "fil_01hzy0000000000000000000a"),
    `https://orvano.example.com/v1/storage/files/${project}/photos/fil_01hzy0000000000000000000a`,
  );
  assert.equal(fake.requests.length, 0);
  client.dispose();
});

test("publicFileUrl encodes its parts and keeps a relative base", () => {
  const client = createClient({ url: "/", project, storage: null });

  assert.equal(
    client.publicFileUrl("a b", "x/y"),
    `/v1/storage/files/${project}/a%20b/x%2Fy`,
  );
  client.dispose();
});

test("publicFileUrl appends a transform in a fixed order (spec 0049)", () => {
  const client = createClient({ url: "/", project, storage: null });

  assert.equal(
    client.publicFileUrl("photos", "f", {
      quality: 70,
      format: "webp",
      fit: "contain",
      height: 20,
      width: 10,
    }),
    `/v1/storage/files/${project}/photos/f?w=10&h=20&fit=contain&format=webp&q=70`,
  );
  assert.equal(
    client.publicFileUrl("photos", "f", { width: 200 }),
    `/v1/storage/files/${project}/photos/f?w=200`,
  );
  assert.equal(
    client.publicFileUrl("photos", "f", {}),
    `/v1/storage/files/${project}/photos/f`,
  );
  client.dispose();
});

test("publicFileUrl refuses a transform the server would refuse, before building a URL", () => {
  const client = createClient({ url: "/", project, storage: null });

  for (const transform of [
    { width: 0 },
    { width: 1.5 },
    { height: 16385 },
    { quality: 0 },
    { quality: 101 },
    { fit: "stretch" as "fill" },
    { format: "gif" as "png" },
  ]) {
    assert.throws(
      () => client.publicFileUrl("photos", "f", transform),
      RangeError,
    );
  }
  client.dispose();
});
