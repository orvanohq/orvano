// The provider and the hooks while a page renders on the server (spec 0023, AC-12).

import assert from "node:assert/strict";
import { afterEach, test } from "node:test";

import { createElement } from "react";
import { renderToString } from "react-dom/server";

import { OrvanoError } from "../../src/core/errors.ts";
import { useOrvano, useSession } from "../../src/next/client.ts";
import { OrvanoProvider } from "../../src/next/server.ts";
import { project } from "./support.ts";

const saved = { ...process.env };
afterEach(() => {
  process.env = { ...saved };
});

function Status() {
  const state = useSession();
  return createElement("p", null, `status:${state.status}`);
}

test("useSession answers loading while the page renders on the server (AC-12)", () => {
  const html = renderToString(
    createElement(
      OrvanoProvider,
      { url: "https://orvano.example.com", project },
      createElement(Status),
    ),
  );

  assert.match(html, /status:loading/);
});

test("the provider reads NEXT_PUBLIC_ORVANO_URL and NEXT_PUBLIC_ORVANO_PROJECT when not given (AC-12)", () => {
  process.env.NEXT_PUBLIC_ORVANO_URL = "https://orvano.example.com";
  process.env.NEXT_PUBLIC_ORVANO_PROJECT = project;
  delete process.env.ORVANO_URL;

  const html = renderToString(
    createElement(OrvanoProvider, null, createElement(Status)),
  );

  assert.match(html, /status:loading/);
});

test("the provider throws a TypeError naming the variable when the URL is missing (AC-1)", () => {
  delete process.env.NEXT_PUBLIC_ORVANO_URL;
  process.env.ORVANO_URL = "http://orvano.internal:8080";

  assert.throws(
    () => renderToString(createElement(OrvanoProvider, { project })),
    /NEXT_PUBLIC_ORVANO_URL/,
  );
});

test("useOrvano and useSession outside the provider throw OrvanoError naming it (AC-12)", () => {
  for (const hook of [useOrvano, useSession]) {
    function Probe() {
      hook();
      return null;
    }
    assert.throws(
      () => renderToString(createElement(Probe)),
      (error: unknown) =>
        error instanceof OrvanoError &&
        error.message.includes("<OrvanoProvider>"),
    );
  }
});

test("a browser client call while rendering on the server throws sdk.browser_only (AC-12)", async () => {
  let call: Promise<unknown> | undefined;
  function Caller() {
    call = useOrvano().auth.getSession();
    return null;
  }

  renderToString(
    createElement(
      OrvanoProvider,
      { url: "https://orvano.example.com", project },
      createElement(Caller),
    ),
  );

  await assert.rejects(
    call!,
    (error: unknown) =>
      error instanceof OrvanoError && error.code === "sdk.browser_only",
  );
});
