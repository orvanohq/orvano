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
