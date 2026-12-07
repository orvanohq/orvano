// Cookie helpers, the access token reader and the options (spec 0023, AC-1, AC-2, AC-7).

import assert from "node:assert/strict";
import { afterEach, test } from "node:test";

import { browserConfig, serverConfig } from "../../src/next/config.ts";
import {
  cookieHeaderWith,
  cookieOptions,
  deletePair,
  readPair,
  refreshMaxAge,
  writePair,
  type TokenPair,
} from "../../src/next/cookies.ts";
import { accessExpiry, isFresh, secondsLeft } from "../../src/next/jwt.ts";
import {
  Jar,
  accessName,
  jwt,
  project,
  refreshName,
  tokenBody,
} from "./support.ts";

const saved = { ...process.env };
afterEach(() => {
  process.env = { ...saved };
});

test("cookie options are HttpOnly, Secure, Lax, Path=/ with whole, non negative seconds (AC-2)", () => {
  assert.deepEqual(cookieOptions(899.9), {
    httpOnly: true,
    secure: true,
    sameSite: "lax",
    path: "/",
    maxAge: 899,
  });
  assert.equal(cookieOptions(-5).maxAge, 0);
});

test("the refresh cookie lives until the session ends, never below 0, and 0 for an unreadable date (AC-2)", () => {
  const now = Date.parse("2026-12-06T10:00:00Z");
  assert.equal(refreshMaxAge("2026-12-06T11:00:00Z", now), 3600);
  assert.equal(refreshMaxAge("2026-12-06T09:00:00Z", now), 0);
  assert.equal(refreshMaxAge("not a date", now), 0);
});

test("writePair writes both cookies in one go and deletePair empties both (AC-2)", () => {
  const jar = new Jar();
  const body = tokenBody();

  writePair(jar, body as unknown as TokenPair);
  deletePair(jar);

  assert.deepEqual(
    jar.writes.map((w) => [w.name, w.value === "" ? "" : "set"]),
    [
      [accessName, "set"],
      [refreshName, "set"],
      [accessName, ""],
      [refreshName, ""],
    ],
  );
});

test("readPair counts an empty cookie as missing (AC-7)", () => {
  assert.deepEqual(
    readPair(new Jar({ [accessName]: "", [refreshName]: "r" })),
    {
      access: undefined,
      refresh: "r",
    },
  );
});

test("cookieHeaderWith replaces or removes only the two session cookies (AC-7)", () => {
  const header = `a=1; ${accessName}=old; b=2; ${refreshName}=orr_old`;

  assert.equal(
    cookieHeaderWith(header, { access: "new", refresh: "orr new" }),
    `a=1; b=2; ${accessName}=new; ${refreshName}=orr%20new`,
  );
  assert.equal(cookieHeaderWith(header, null), "a=1; b=2");
  assert.equal(cookieHeaderWith(null, null), "");
});

test("the access token reader takes exp from the payload and never trusts a bad one (AC-7)", () => {
  const now = Date.now();
  const fresh = jwt(120);
  assert.ok(Math.abs((accessExpiry(fresh) ?? 0) - (now + 120_000)) < 2000);
  assert.equal(isFresh(fresh, now), true);
  assert.equal(isFresh(jwt(59), now), false);
  assert.equal(isFresh(undefined), false);
  for (const bad of [
    "",
    "abc",
    "a..c",
    "a.!!!.c",
    `a.${btoa('{"exp":"soon"}')}.c`,
  ]) {
    assert.equal(accessExpiry(bad), null, bad);
    assert.equal(isFresh(bad), false, bad);
    assert.equal(secondsLeft(bad), 0, bad);
  }
  assert.equal(secondsLeft(jwt(-30)), 0);
});

test("the browser's settings never come from ORVANO_URL (AC-1, AC-12)", () => {
  process.env.ORVANO_URL = "http://orvano.internal:8080";
  process.env.NEXT_PUBLIC_ORVANO_URL = "https://orvano.example.com";
  process.env.NEXT_PUBLIC_ORVANO_PROJECT = project;

  assert.equal(browserConfig({}).url, "https://orvano.example.com");
  assert.equal(serverConfig().url, "http://orvano.internal:8080");

  delete process.env.NEXT_PUBLIC_ORVANO_URL;
  assert.throws(() => browserConfig({}), /NEXT_PUBLIC_ORVANO_URL/);
});

test("an empty environment value counts as unset, and options win over the environment (AC-1)", () => {
  process.env.ORVANO_URL = "";
  process.env.NEXT_PUBLIC_ORVANO_URL = "https://public.example.com";
  process.env.NEXT_PUBLIC_ORVANO_PROJECT = project;

  assert.equal(serverConfig().url, "https://public.example.com");
  assert.equal(
    serverConfig({ url: "https://given.example.com" }).url,
    "https://given.example.com",
  );
  assert.equal(serverConfig().apiPath, "/api/orvano");
  assert.equal(
    serverConfig({ apiPath: "/base/api/orvano" }).apiPath,
    "/base/api/orvano",
  );
});

test("a bad project or retries option throws a TypeError (AC-1)", () => {
  const url = "https://orvano.example.com";
  assert.throws(() => serverConfig({ url, project: "nope" }), TypeError);
  assert.throws(() => serverConfig({ url, project, retries: 11 }), TypeError);
  assert.throws(() => serverConfig({ url, project, timeout: -1 }), TypeError);
});
