// AdminApi against a stub server (spec 0040, AC-6): the cookie, CSRF and Origin rules every console call follows.
import assert from "node:assert/strict";
import { createServer, type IncomingHttpHeaders } from "node:http";
import type { AddressInfo } from "node:net";
import { after, before, test } from "node:test";

import { AdminApi, field } from "../src/api.ts";
import { StepFailure } from "../src/report.ts";

const seen: { method: string; url: string; headers: IncomingHttpHeaders }[] =
  [];
let sessionReads = 0;
let base = "";

/** The headers of the last request the stub saw. */
function lastHeaders(): IncomingHttpHeaders {
  const last = seen.at(-1);
  assert.ok(last, "the stub saw a request");
  return last.headers;
}

const server = createServer((req, res) => {
  seen.push({
    method: req.method ?? "",
    url: req.url ?? "",
    headers: req.headers,
  });
  res.setHeader("Content-Type", "application/json");
  if (req.url === "/v1/setup/claim") {
    res.statusCode = 201;
    res.setHeader("Set-Cookie", [
      "other=1; Path=/",
      "__Host-orvano_session=sess123; Path=/; Secure; HttpOnly; SameSite=Lax",
    ]);
    res.end("{}");
    return;
  }
  if (req.url === "/v1/account/session") {
    sessionReads += 1;
    // The membership arrives through the outbox, so the first read says "none".
    res.end(
      JSON.stringify(
        sessionReads === 1
          ? { access: "none" }
          : { access: "member", role: "admin", csrf_token: "csrf456" },
      ),
    );
    return;
  }
  res.statusCode = req.url === "/v1/missing" ? 404 : 200;
  res.end(req.url === "/v1/plain" ? "not json" : '{"id":"prj_1"}');
});

before(async () => {
  await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", resolve));
  base = `http://127.0.0.1:${(server.address() as AddressInfo).port}`;
});
after(() => {
  server.close();
});

test("a claim's session cookie is adopted once the admin membership appears, then every change carries cookie, CSRF and Origin (AC-6)", async () => {
  const api = new AdminApi(base);
  const claim = await api.expect(201, "POST", "/v1/setup/claim", { a: 1 });
  assert.equal(lastHeaders().origin, base);
  assert.equal(lastHeaders()["orvano-csrf"], undefined);
  assert.equal(lastHeaders().cookie, undefined);

  await api.adoptSession(claim, "POST /v1/setup/claim");
  assert.ok(
    sessionReads >= 2,
    "it polled the session until the membership showed",
  );
  assert.deepEqual(api.session, { cookie: "sess123", csrf: "csrf456" });

  api.project = "prj_1";
  await api.send("POST", "/v1/platforms", { kind: "web" }, { project: true });
  const post = lastHeaders();
  assert.equal(post.cookie, "__Host-orvano_session=sess123");
  assert.equal(post["orvano-csrf"], "csrf456");
  assert.equal(post.origin, base);
  assert.equal(post["orvano-project"], "prj_1");
  assert.equal(post["content-type"], "application/json");

  await api.send("GET", "/v1/projects");
  const get = lastHeaders();
  assert.equal(get.cookie, "__Host-orvano_session=sess123");
  assert.equal(get["orvano-csrf"], undefined, "a read sends no CSRF token");
  assert.equal(get.origin, undefined);
  assert.equal(get["orvano-project"], undefined);
});

test("an answer with no session cookie fails the step", async () => {
  const api = new AdminApi(base);
  const answer = await api.send("GET", "/v1/projects");
  await assert.rejects(
    api.adoptSession(answer, "POST /v1/account/sessions"),
    (e: unknown) => {
      assert.ok(e instanceof StepFailure);
      assert.match(e.message, /set no __Host-orvano_session cookie/);
      return true;
    },
  );
});

test("a wrong status names the call and the answer; a project call with no project stops before sending", async () => {
  const api = new AdminApi(base);
  await assert.rejects(
    api.expect(200, "GET", "/v1/missing"),
    /GET \/v1\/missing answered 404, expected 200/,
  );
  const before = seen.length;
  await assert.rejects(
    api.send("POST", "/v1/platforms", {}, { project: true }),
    /needs a project, and none exists yet/,
  );
  assert.equal(seen.length, before, "nothing was sent");
});

test("field reads a string field, and fails on a missing one or a body that is not JSON", async () => {
  const api = new AdminApi(base);
  const answer = await api.send("GET", "/v1/projects");
  assert.equal(field(answer, "id", "GET /v1/projects"), "prj_1");
  assert.throws(
    () => field(answer, "name", "GET /v1/projects"),
    /answered no "name"/,
  );
  const plain = await api.send("GET", "/v1/plain");
  assert.equal(plain.body, undefined);
  assert.throws(
    () => field(plain, "id", "GET /v1/plain"),
    /answered no "id": not json/,
  );
});
