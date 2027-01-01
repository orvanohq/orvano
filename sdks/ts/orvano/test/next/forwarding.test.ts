import assert from "node:assert/strict";
import { beforeEach, test } from "node:test";

import { NextRequest } from "next/server.js";

import {
  clientAddress,
  forwardingHeaders,
  normalizeAddress,
  type Forwarding,
} from "../../src/next/forwarding.ts";
import { orvanoProxy } from "../../src/next/proxy.ts";
import { createRouteHandlers } from "../../src/next/route-handlers.ts";
import { createServerClientWith } from "../../src/next/server-client.ts";
import {
  FakeFetch,
  Jar,
  accessName,
  json,
  jwt,
  problem,
  project,
  refreshName,
  resetRefreshRegistry,
  scope,
  tokenBody,
  url,
  user,
  userSession,
} from "./support.ts";

beforeEach(resetRefreshRegistry);

const forwardingKey = `ork_${"0123456789abcdefghjkmnpqrstvwxyz".repeat(2).slice(0, 48)}`;

function settings(extra: Partial<Forwarding> = {}): Forwarding {
  return {
    key: forwardingKey,
    clientIp: undefined,
    trustedProxyHops: 1,
    ...extra,
  };
}

test("the address is the hops-th X-Forwarded-For value from the right, else X-Real-Ip, else none (AC-16)", () => {
  const headers = (values: Record<string, string>) => new Headers(values);

  assert.equal(
    clientAddress(
      settings(),
      headers({ "x-forwarded-for": "198.51.100.1, 203.0.113.7" }),
    ),
    "203.0.113.7",
  );
  assert.equal(
    clientAddress(
      settings({ trustedProxyHops: 2 }),
      headers({ "x-forwarded-for": "198.51.100.1, 203.0.113.7" }),
    ),
    "198.51.100.1",
  );
  assert.equal(
    clientAddress(
      settings({ trustedProxyHops: 3 }),
      headers({ "x-forwarded-for": "198.51.100.1, 203.0.113.7" }),
    ),
    null,
  );
  assert.equal(
    clientAddress(settings(), headers({ "x-real-ip": "2001:db8::7" })),
    "2001:db8::7",
  );
  assert.equal(clientAddress(settings(), headers({})), null);
  assert.equal(
    clientAddress(
      settings({ clientIp: (h) => h.get("cf-connecting-ip") }),
      headers({
        "cf-connecting-ip": "203.0.113.9",
        "x-forwarded-for": "1.1.1.1",
      }),
    ),
    "203.0.113.9",
  );
});

test("an address loses its port and brackets, and anything else is no address", () => {
  assert.equal(normalizeAddress("203.0.113.7:51000"), "203.0.113.7");
  assert.equal(normalizeAddress("[2001:db8::1]:443"), "2001:db8::1");
  assert.equal(normalizeAddress(" ::ffff:203.0.113.7 "), "::ffff:203.0.113.7");
  for (const bad of [
    "unknown",
    "300.1.1.1",
    "1.2.3",
    "fe80::1%eth0",
    "",
    null,
    "_hidden",
  ]) {
    assert.equal(normalizeAddress(bad), null, String(bad));
  }
});

test("without a key or an address no forwarding header is sent", () => {
  const headers = new Headers({ "x-forwarded-for": "203.0.113.7" });
  assert.deepEqual(forwardingHeaders(settings({ key: null }), headers), {});
  assert.deepEqual(forwardingHeaders(settings(), new Headers()), {});
  assert.deepEqual(forwardingHeaders(settings(), headers), {
    "Orvano-Forwarding-Key": forwardingKey,
    "Orvano-Client-Ip": "203.0.113.7",
  });
});

test("the server client sends the forwarding headers on every call, the session read included (AC-16)", async () => {
  const fake = new FakeFetch(
    json(200, tokenBody()),
    json(200, { user, session: userSession() }),
  );
  const jar = new Jar();
  const client = createServerClientWith(
    {
      ...scope(jar),
      headers: () =>
        Promise.resolve(new Headers({ "x-forwarded-for": "203.0.113.7" })),
    },
    { url, project, fetch: fake.fetch, retries: 0, forwardingKey },
  );

  await client.auth.signInWithPassword({
    email: "a@example.com",
    password: "correct horse",
  });
  await client.session.get();

  assert.equal(fake.requests.length, 2);
  for (const seen of fake.requests) {
    assert.equal(seen.headers["orvano-forwarding-key"], forwardingKey);
    assert.equal(seen.headers["orvano-client-ip"], "203.0.113.7");
  }
});

test("the key comes from ORVANO_FORWARDING_KEY, and a bad key or option throws without showing the key", () => {
  const saved = { ...process.env };
  try {
    process.env.ORVANO_FORWARDING_KEY = "ork_not-a-key";
    assert.throws(
      () => createServerClientWith(scope(new Jar()), { url, project }),
      (error: Error) =>
        error instanceof TypeError &&
        /ORVANO_FORWARDING_KEY/.test(error.message) &&
        !error.message.includes("not-a-key"),
    );
  } finally {
    process.env = saved;
  }
  assert.throws(
    () =>
      createServerClientWith(scope(new Jar()), {
        url,
        project,
        trustedProxyHops: 0,
      }),
    /trustedProxyHops/,
  );
  assert.throws(
    () =>
      createServerClientWith(scope(new Jar()), {
        url,
        project,
        trustedProxyHops: 11,
      }),
    /trustedProxyHops/,
  );
});

test("the token route and the proxy send the forwarding headers on their refresh and read (AC-16)", async () => {
  const cookie = (access: string) =>
    `${accessName}=${access}; ${refreshName}=orr_1`;

  // The read comes first, and its answer makes the route refresh.
  const routeFetch = new FakeFetch(
    problem(401, "auth.token_expired"),
    json(200, tokenBody()),
  );
  await createRouteHandlers({
    url,
    project,
    fetch: routeFetch.fetch,
    forwardingKey,
  }).POST(
    new NextRequest("https://app.test/api/orvano/token", {
      method: "POST",
      headers: {
        cookie: cookie(jwt(600)),
        "sec-fetch-site": "same-origin",
        "x-forwarded-for": "203.0.113.7",
      },
    }),
  );
  assert.equal(routeFetch.requests.length, 2);
  for (const seen of routeFetch.requests) {
    assert.equal(seen.headers["orvano-client-ip"], "203.0.113.7");
    assert.equal(seen.headers["orvano-forwarding-key"], forwardingKey);
  }

  resetRefreshRegistry();
  const proxyFetch = new FakeFetch(json(200, tokenBody()));
  await orvanoProxy(
    new NextRequest("https://app.test/account", {
      headers: { cookie: cookie(jwt(10)), "x-real-ip": "2001:db8::7" },
    }),
    { url, project, fetch: proxyFetch.fetch, forwardingKey },
  );
  assert.equal(proxyFetch.only.headers["orvano-client-ip"], "2001:db8::7");
});
