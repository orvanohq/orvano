import assert from "node:assert/strict";
import { test } from "node:test";

import {
  OrvanoApiError,
  OrvanoError,
  OrvanoNetworkError,
  createClient,
  createTransport,
  isOrvanoError,
  type ApiCall,
} from "../../src/index.ts";
import { createAdminClient } from "../../src/server.ts";
import {
  createTusSender,
  parseRetryAfter,
} from "../../src/core/create-transport.ts";
import { FakeFetch, json, problem, project, url } from "./fake-fetch.ts";

function call(overrides: Partial<ApiCall> = {}): ApiCall {
  return {
    operation: "widget.create",
    method: "POST",
    path: "/v1/widgets",
    body: { name: "a" },
    authenticated: false,
    projectScope: "required",
    idempotent: true,
    dryRun: false,
    secretResponse: false,
    ...overrides,
  };
}

const read = (overrides: Partial<ApiCall> = {}) =>
  call({
    operation: "widget.get",
    method: "GET",
    body: undefined,
    idempotent: false,
    ...overrides,
  });

// ---- AC-1: options

test("createClient checks every option and names the bad one", () => {
  const cases: [Record<string, unknown>, RegExp][] = [
    [{ url: "orvano.test", project }, /url/],
    [{ url: "ftp://orvano.test", project }, /url/],
    [{ url: "https://orvano.test?x=1", project }, /url/],
    [{ url: "https://user:pw@orvano.test", project }, /url/],
    [{ url, project: "nope" }, /project/],
    [{ url, project, retries: 11 }, /retries/],
    [{ url, project, retries: 1.5 }, /retries/],
    [{ url, project, timeout: -1 }, /timeout/],
    [{ url, project, timeout: 600_001 }, /timeout/],
    [{ url, project, storage: {} }, /storage/],
    [{ url, project, fetch: "no" }, /fetch/],
  ];
  for (const [options, name] of cases) {
    assert.throws(
      () => createClient(options as never),
      (error: unknown) =>
        error instanceof TypeError && name.test(error.message),
    );
  }
});

test("createClient sends nothing and answers the services and the session helpers", () => {
  const fake = new FakeFetch();
  const client = createClient({
    url,
    project,
    fetch: fake.fetch,
    storage: null,
  });
  assert.equal(fake.requests.length, 0);
  for (const name of [
    "auth",
    "contract",
    "session",
    "handleEmailLink",
    "dispose",
  ]) {
    assert.ok(name in client, name);
  }
  client.dispose();
});

test('createClient accepts the url "/" with no page, and a request then needs one', async () => {
  const fake = new FakeFetch();
  const client = createClient({
    url: "/",
    project,
    fetch: fake.fetch,
    storage: null,
  });
  await assert.rejects(client.contract.getErrors(), TypeError);
  assert.equal(fake.requests.length, 0);
});

// ---- AC-2: the request

for (const value of ["", ".", ".."]) {
  test(`a call with ${JSON.stringify(value)} for an ID is refused and sends nothing`, async () => {
    const fake = new FakeFetch();
    const admin = createAdminClient({
      url,
      project,
      apiKey: "ork_test",
      fetch: fake.fetch,
    });
    const refused = (error: unknown) =>
      error instanceof TypeError &&
      /an ID or a name in its path/.test(error.message);

    await assert.rejects(
      admin.user.endSession("usr_1", value as never),
      refused,
    );
    await assert.rejects(
      admin.user.endSession(value as never, "uss_1"),
      refused,
    );
    await assert.rejects(admin.db.from("posts").find(value), refused);
    await assert.rejects(
      admin.file.upload(
        value,
        { file: new Blob(["a"]) },
        { resumable: "always" },
      ),
      refused,
    );
    assert.equal(fake.requests.length, 0);
  });
}

test("an ID that only holds dots and a slash stays one part of the path", async () => {
  const fake = new FakeFetch(json(200, {}), json(200, {}));
  const transport = createTransport({ url, project, fetch: fake.fetch });
  await transport.request(
    read({ path: `/v1/widgets/${encodeURIComponent("../x")}` }),
  );
  await transport.request(
    read({ path: `/v1/widgets/${encodeURIComponent("...")}` }),
  );

  assert.deepEqual(
    fake.requests.map((sent) => sent.url),
    [`${url}/v1/widgets/..%2Fx`, `${url}/v1/widgets/...`],
  );
});

test("a call goes to url plus path with its query, headers, body and project", async () => {
  const fake = new FakeFetch(json(200, { ok: true }));
  const transport = createTransport({
    url: "https://orvano.test/base/",
    project,
    fetch: fake.fetch,
  });
  const answer = await transport.request(
    read({
      path: "/v1/widgets",
      query: { limit: 20, archived: false, cursor: undefined, owner: null },
      headers: { "X-Test": "1" },
    }),
  );

  assert.deepEqual(answer, { ok: true });
  const sent = fake.only;
  assert.equal(
    sent.url,
    "https://orvano.test/base/v1/widgets?limit=20&archived=false",
  );
  assert.equal(sent.method, "GET");
  assert.equal(sent.headers["accept"], "application/json");
  assert.equal(sent.headers["x-test"], "1");
  assert.equal(sent.headers["orvano-project"], project);
  assert.equal(sent.headers["content-type"], undefined);
  assert.equal(sent.headers["authorization"], undefined);
  // Outside a browser page the field is left out: some server runtimes refuse it.
  assert.equal(sent.credentials, undefined);
});

test("a body goes as JSON, and the call's own project wins", async () => {
  const fake = new FakeFetch(json(201, { id: "w" }));
  const transport = createTransport({ url, project, fetch: fake.fetch });
  await transport.request(call({ project: "prj_other" }));
  assert.equal(fake.only.headers["content-type"], "application/json");
  assert.deepEqual(fake.only.body, { name: "a" });
  assert.equal(fake.only.headers["orvano-project"], "prj_other");
});

test("a call with no project scope sends no project, and a required one with none throws first", async () => {
  const fake = new FakeFetch(json(200, {}));
  await createTransport({ url, project, fetch: fake.fetch }).request(
    read({ projectScope: "none" }),
  );
  assert.equal(fake.only.headers["orvano-project"], undefined);

  const bare = createTransport({ url, fetch: fake.fetch });
  await assert.rejects(bare.request(read()), TypeError);
  assert.equal(fake.requests.length, 1);
});

// ---- AC-3: keys and dry runs

test("an idempotent call sends one fresh key, and the caller's when given", async () => {
  const fake = new FakeFetch(json(201, {}), json(201, {}), json(201, {}));
  const transport = createTransport({ url, project, fetch: fake.fetch });
  await transport.request(call());
  await transport.request(call());
  await transport.request(call(), { idempotencyKey: "mine" });
  const [a, b, c] = fake.requests.map((r) => r.headers["idempotency-key"]);
  assert.match(a!, /^[0-9a-f-]{36}$/);
  assert.notEqual(a, b);
  assert.equal(c, "mine");
});

test("a dry run sends Orvano-Dry-Run and no key; a call that is not idempotent sends no key", async () => {
  const fake = new FakeFetch(json(200, {}), json(200, {}));
  const transport = createTransport({ url, project, fetch: fake.fetch });
  await transport.request(call({ dryRun: true }));
  await transport.request(call({ idempotent: false }));
  assert.equal(fake.requests[0]!.headers["orvano-dry-run"], "true");
  assert.equal(fake.requests[0]!.headers["idempotency-key"], undefined);
  assert.equal(fake.requests[1]!.headers["idempotency-key"], undefined);
});

// ---- AC-4: retries

test("a safe call is retried after no answer, 429, 502, 503, 504 and 409 in progress, with the same key", async () => {
  const fake = new FakeFetch(
    new TypeError("fetch failed"),
    problem(429, "rate_limit.exceeded", {}, { "Retry-After": "0" }),
    problem(502, "proxy.bad_gateway", {}, { "Retry-After": "0" }),
    problem(503, "server.unavailable", {}, { "Retry-After": "0" }),
    problem(504, "proxy.timeout", {}, { "Retry-After": "0" }),
    problem(409, "idempotency.in_progress", {}, { "Retry-After": "0" }),
    json(201, { id: "w" }),
  );
  const transport = createTransport({
    url,
    project,
    fetch: fake.fetch,
    retries: 10,
  });
  const answer = await transport.request(call());
  assert.deepEqual(answer, { id: "w" });
  assert.equal(fake.requests.length, 7);
  assert.equal(
    new Set(fake.requests.map((r) => r.headers["idempotency-key"])).size,
    1,
  );
});

test("retries stop at the retries option, and 0 turns them off", async () => {
  const fake = new FakeFetch(
    ...Array.from({ length: 3 }, () =>
      problem(503, "server.unavailable", {}, { "Retry-After": "0" }),
    ),
  );
  await assert.rejects(
    createTransport({ url, project, fetch: fake.fetch }).request(read()),
    OrvanoApiError,
  );
  assert.equal(fake.requests.length, 3);

  const once = new FakeFetch(
    problem(503, "server.unavailable", {}, { "Retry-After": "0" }),
  );
  await assert.rejects(
    createTransport({ url, project, fetch: once.fetch, retries: 0 }).request(
      read(),
    ),
    OrvanoApiError,
  );
  assert.equal(once.requests.length, 1);
});

test("a call that is not safe is never retried", async () => {
  const fake = new FakeFetch(
    problem(503, "server.unavailable", {}, { "Retry-After": "0" }),
  );
  await assert.rejects(
    createTransport({ url, project, fetch: fake.fetch }).request(
      call({ idempotent: false }),
    ),
  );
  assert.equal(fake.requests.length, 1);
});

test("other answers, response_unavailable included, are thrown at once", async () => {
  for (const answer of [
    problem(400, "request.validation_failed"),
    problem(409, "idempotency.response_unavailable"),
    problem(500, "server.error"),
  ]) {
    const fake = new FakeFetch(answer);
    await assert.rejects(
      createTransport({ url, project, fetch: fake.fetch }).request(call()),
      OrvanoApiError,
    );
    assert.equal(fake.requests.length, 1);
  }
});

test("a secret answer call is retried only after 429, 503 and 409 in progress", async () => {
  for (const failure of [
    new TypeError("fetch failed"),
    problem(502, "proxy.bad_gateway"),
    problem(504, "proxy.timeout"),
  ]) {
    const fake = new FakeFetch(failure);
    await assert.rejects(
      createTransport({ url, project, fetch: fake.fetch }).request(
        call({ secretResponse: true }),
      ),
    );
    assert.equal(fake.requests.length, 1);
  }
  const fake = new FakeFetch(
    problem(429, "rate_limit.exceeded", {}, { "Retry-After": "0" }),
    problem(409, "idempotency.in_progress", {}, { "Retry-After": "0" }),
    json(200, { ok: 1 }),
  );
  await createTransport({ url, project, fetch: fake.fetch }).request(
    call({ secretResponse: true }),
  );
  assert.equal(fake.requests.length, 3);

  // A dry run of it holds no secret, so it retries like any safe call.
  const dry = new FakeFetch(new TypeError("fetch failed"), json(200, {}));
  await createTransport({ url, project, fetch: dry.fetch }).request(
    call({ secretResponse: true, dryRun: true }),
  );
  assert.equal(dry.requests.length, 2);
});

test("a Retry-After over 10 seconds is thrown at once", async () => {
  const fake = new FakeFetch(
    problem(429, "rate_limit.exceeded", {}, { "Retry-After": "11" }),
  );
  const error = await createTransport({ url, project, fetch: fake.fetch })
    .request(read())
    .catch((e: unknown) => e);
  assert.ok(error instanceof OrvanoApiError);
  assert.equal(error.retryAfter, 11);
  assert.equal(fake.requests.length, 1);
});

test("Retry-After reads seconds and HTTP dates", () => {
  assert.equal(parseRetryAfter("3"), 3);
  assert.equal(parseRetryAfter(null), null);
  assert.equal(parseRetryAfter("soon"), null);
  assert.equal(parseRetryAfter(new Date(Date.now() - 5000).toUTCString()), 0);
  const later = parseRetryAfter(new Date(Date.now() + 4000).toUTCString())!;
  assert.ok(later >= 3 && later <= 5, String(later));
});

test("with no Retry-After the wait backs off", async () => {
  const fake = new FakeFetch(problem(503, "server.unavailable"), json(200, {}));
  const started = Date.now();
  await createTransport({
    url,
    project,
    fetch: fake.fetch,
    retries: 1,
  }).request(read());
  const waited = Date.now() - started;
  assert.ok(waited >= 240 && waited < 1500, String(waited));
});

// ---- AC-5: timeouts and aborts

test("an attempt that takes too long is a timed out network error, and is retried", async () => {
  const fake = new FakeFetch("hang", json(200, { ok: 1 }));
  assert.deepEqual(
    await createTransport({
      url,
      project,
      fetch: fake.fetch,
      timeout: 20,
    }).request(read()),
    { ok: 1 },
  );

  const slow = new FakeFetch("hang");
  const error = await createTransport({
    url,
    project,
    fetch: slow.fetch,
    timeout: 20,
    retries: 0,
  })
    .request(read())
    .catch((e: unknown) => e);
  assert.ok(error instanceof OrvanoNetworkError);
  assert.equal(error.timedOut, true);
  assert.equal(error.name, "OrvanoNetworkError");
});

test("a caller's abort rejects with its reason, unwrapped and not retried, during a request or a wait", async () => {
  const fake = new FakeFetch("hang");
  const controller = new AbortController();
  const pending = createTransport({ url, project, fetch: fake.fetch }).request(
    read(),
    { signal: controller.signal },
  );
  const reason = new Error("stop");
  setTimeout(() => controller.abort(reason), 10);
  await assert.rejects(pending, (e: unknown) => e === reason);
  assert.equal(fake.requests.length, 1);

  const waiting = new FakeFetch(
    problem(503, "server.unavailable", {}, { "Retry-After": "5" }),
  );
  const later = new AbortController();
  const second = createTransport({
    url,
    project,
    fetch: waiting.fetch,
  }).request(read(), { signal: later.signal });
  setTimeout(() => later.abort(reason), 20);
  const started = Date.now();
  await assert.rejects(second, (e: unknown) => e === reason);
  assert.ok(Date.now() - started < 1000);
});

// ---- AC-6: answers and errors

test("2xx with no body answers undefined", async () => {
  const fake = new FakeFetch(
    new Response(null, { status: 204 }),
    new Response("", { status: 202 }),
  );
  const transport = createTransport({ url, project, fetch: fake.fetch });
  assert.equal(await transport.request(call()), undefined);
  assert.equal(await transport.request(call()), undefined);
});

test("a problem becomes an OrvanoApiError with every field", async () => {
  const fake = new FakeFetch(
    problem(
      422,
      "request.validation_failed",
      {
        docs_url: "https://docs/x",
        request_id: "req_1",
        errors: [
          {
            in: "body",
            field: "name",
            code: "required",
            detail: "Name is required.",
          },
        ],
      },
      { "Retry-After": "2" },
    ),
  );
  const error = await createTransport({ url, project, fetch: fake.fetch })
    .request(call({ idempotent: false }))
    .catch((e: unknown) => e);
  assert.ok(error instanceof OrvanoApiError);
  assert.ok(error instanceof OrvanoError);
  assert.equal(error.name, "OrvanoApiError");
  assert.equal(error.status, 422);
  assert.equal(error.code, "request.validation_failed");
  assert.equal(error.title, "Problem");
  assert.equal(error.detail, "request.validation_failed happened.");
  assert.equal(error.message, error.detail);
  assert.equal(error.hint, "Try again.");
  assert.equal(error.docsUrl, "https://docs/x");
  assert.equal(error.requestId, "req_1");
  assert.equal(error.errors.length, 1);
  assert.equal(error.retryAfter, 2);
  assert.equal(error.operation, "widget.create");
  assert.ok(isOrvanoError(error));
  assert.ok(isOrvanoError(error, "request.validation_failed"));
  assert.ok(!isOrvanoError(error, "auth.token_expired"));
  assert.ok(!isOrvanoError(new Error("x")));
});

test("missing problem fields get defaults, and the request ID falls back to the header", async () => {
  const fake = new FakeFetch(
    new Response(JSON.stringify({ code: "x.y" }), {
      status: 400,
      headers: { "Orvano-Request-Id": "req_h" },
    }),
  );
  const error = (await createTransport({ url, project, fetch: fake.fetch })
    .request(read())
    .catch((e: unknown) => e)) as OrvanoApiError;
  assert.equal(error.title, "");
  assert.equal(error.detail, "Orvano answered 400.");
  assert.equal(error.hint, "");
  assert.equal(error.docsUrl, null);
  assert.equal(error.requestId, "req_h");
  assert.deepEqual(error.errors, []);
  assert.equal(error.retryAfter, null);
});

test("an answer that is not a problem, a 304 and a 2xx that is not JSON are unexpected", async () => {
  for (const answer of [
    new Response("<html>Bad gateway</html>", {
      status: 418,
      headers: { "Orvano-Request-Id": "req_p" },
    }),
    new Response(null, { status: 304 }),
    new Response("not json", { status: 200 }),
  ]) {
    const fake = new FakeFetch(answer);
    const error = (await createTransport({ url, project, fetch: fake.fetch })
      .request(read())
      .catch((e: unknown) => e)) as OrvanoApiError;
    assert.ok(error instanceof OrvanoApiError);
    assert.equal(error.code, "sdk.unexpected_response");
    assert.equal(error.status, answer.status);
  }
});

test("no answer is an OrvanoNetworkError with the failure as cause", async () => {
  const failure = new TypeError("fetch failed");
  const fake = new FakeFetch(failure);
  const error = (await createTransport({
    url,
    project,
    fetch: fake.fetch,
    retries: 0,
  })
    .request(read())
    .catch((e: unknown) => e)) as OrvanoNetworkError;
  assert.ok(error instanceof OrvanoNetworkError);
  assert.equal(error.timedOut, false);
  assert.equal(error.cause, failure);
  assert.equal(error.operation, "widget.get");
});

// ---- AC-7: no cache

test("a repeated read sends no If-None-Match", async () => {
  const fake = new FakeFetch(
    json(200, { a: 1 }, { ETag: '"v1"' }),
    json(200, { a: 1 }, { ETag: '"v1"' }),
  );
  const transport = createTransport({ url, fetch: fake.fetch });
  await transport.request(read({ projectScope: "none" }));
  await transport.request(read({ projectScope: "none" }));
  assert.equal(fake.requests.length, 2);
  assert.ok(
    fake.requests.every((r) => r.headers["if-none-match"] === undefined),
  );
});

// ---- AC-15: credentials

test("a credential adds headers per call, recovers a 401 once and observes 2xx bodies that are not dry runs", async () => {
  const seen: unknown[] = [];
  let recovers = 0;
  const fake = new FakeFetch(
    problem(401, "auth.token_expired"),
    json(200, { n: 1 }),
    json(200, { n: 2 }),
    problem(401, "auth.token_expired"),
    problem(401, "auth.token_expired"),
  );
  const transport = createTransport({
    url,
    project,
    fetch: fake.fetch,
    credential: {
      headers: (c): Record<string, string> =>
        c.authenticated ? { Authorization: `Bearer t${recovers}` } : {},
      recover: () => {
        recovers++;
        return Promise.resolve(true);
      },
      observe: (_c, body) => {
        seen.push(body);
      },
    },
  });

  assert.deepEqual(await transport.request(read({ authenticated: true })), {
    n: 1,
  });
  assert.equal(fake.requests[0]!.headers["authorization"], "Bearer t0");
  assert.equal(fake.requests[1]!.headers["authorization"], "Bearer t1");
  await transport.request(call({ dryRun: true }));
  assert.equal(fake.requests[2]!.headers["authorization"], undefined);
  assert.deepEqual(seen, [{ n: 1 }]);

  await assert.rejects(
    transport.request(read({ authenticated: true })),
    (e: unknown) => isOrvanoError(e, "auth.token_expired"),
  );
  assert.equal(recovers, 2);
});

test("createTransport refuses a bad credentials mode", () => {
  assert.throws(
    () => createTransport({ url, credentials: "all" as never }),
    TypeError,
  );
});

test("a credential header whose value is undefined is left out", async () => {
  const fake = new FakeFetch(json(200, {}));
  const transport = createTransport({
    url,
    project,
    fetch: fake.fetch,
    credential: {
      headers: () => ({ Authorization: undefined, "X-Kept": "1" }),
    },
  });
  await transport.request(read());
  assert.equal("authorization" in fake.only.headers, false);
  assert.equal(fake.only.headers["x-kept"], "1");
});

// ---- spec 0041: a multipart form body and a binary answer

const upload = (form: ApiCall["form"]) =>
  call({
    operation: "file.upload",
    path: "/v1/storage/avatars/files",
    body: undefined,
    form,
  });

test("a form goes as multipart: a Blob as a file, text as text, an object as a JSON part, undefined left out", async () => {
  const fake = new FakeFetch(json(201, { id: "fil_1" }));
  const transport = createTransport({ url, project, fetch: fake.fetch });
  const file = new File(["hello"], "hello.txt", { type: "text/plain" });

  const answer = await transport.request(
    upload({ file, name: "greeting", metadata: { a: 1 }, owner_id: undefined }),
  );

  assert.deepEqual(answer, { id: "fil_1" });
  const sent = fake.only;
  // fetch writes the multipart Content-Type with its boundary itself.
  assert.equal(sent.headers["content-type"], undefined);
  assert.equal(sent.headers["accept"], "application/json");
  assert.ok(sent.headers["idempotency-key"]);
  const form = sent.form!;
  assert.equal(form.has("owner_id"), false);
  assert.equal(form.getAll("file").length, 1);
  const part = form.get("file") as File;
  assert.equal(part.name, "hello.txt");
  assert.equal(part.type, "text/plain");
  assert.equal(await part.text(), "hello");
  assert.equal(form.get("name"), "greeting");
  const metadata = form.get("metadata") as Blob;
  assert.equal(metadata.type, "application/json");
  assert.deepEqual(JSON.parse(await metadata.text()), { a: 1 });
});

test("a retried form is built again, with the same key and the same bytes", async () => {
  const fake = new FakeFetch(
    problem(503, "server.unavailable", {}, { "Retry-After": "0" }),
    json(201, { id: "fil_1" }),
  );
  const transport = createTransport({ url, project, fetch: fake.fetch });

  await transport.request(upload({ file: new Blob(["abc"]) }));

  assert.equal(fake.requests.length, 2);
  const [first, second] = fake.requests;
  assert.notEqual(first!.form, second!.form);
  assert.equal(await (second!.form!.get("file") as Blob).text(), "abc");
  assert.equal(
    first!.headers["idempotency-key"],
    second!.headers["idempotency-key"],
  );
});

test("a binary answer is a Blob of the bytes, whatever its type", async () => {
  const bytes = new Uint8Array([0, 1, 2, 255]);
  const fake = new FakeFetch(
    new Response(bytes, {
      status: 200,
      headers: { "Content-Type": "application/json" },
    }),
  );
  const transport = createTransport({ url, project, fetch: fake.fetch });

  const answer = await transport.request<Blob>(
    read({ path: "/v1/storage/avatars/files/fil_1/content", answer: "binary" }),
  );

  assert.ok(answer instanceof Blob);
  assert.deepEqual(new Uint8Array(await answer.arrayBuffer()), bytes);
  assert.equal(fake.only.headers["accept"], "*/*");
});

test("a binary call's problem is still an OrvanoApiError", async () => {
  const fake = new FakeFetch(problem(404, "storage.file_not_found"));
  const transport = createTransport({ url, project, fetch: fake.fetch });

  await assert.rejects(
    transport.request(read({ answer: "binary" })),
    (error: unknown) =>
      error instanceof OrvanoApiError &&
      error.code === "storage.file_not_found",
  );
});

test("an abort at any moment before the send is heard, by a call and by a tus request", async () => {
  const reason = new Error("stop");
  for (const kind of ["call", "tus"]) {
    for (let turns = 0; turns < 25; turns++) {
      // A server that answers after a while, unless the request was aborted.
      const fake = new FakeFetch(async (request) => {
        await new Promise((resolve) => setTimeout(resolve, 2));
        return request.signal?.aborted
          ? new DOMException("aborted", "AbortError")
          : json(200, {});
      });
      const credential = {
        headers: () => Promise.resolve({ Authorization: "Bearer t" }),
      };
      const controller = new AbortController();
      const { signal } = controller;
      const settings = { url, project, fetch: fake.fetch, credential };
      const sent =
        kind === "call"
          ? createTransport(settings).request(read({ authenticated: true }), {
              signal,
            })
          : createTusSender(settings)({
              method: "PATCH",
              path: "/v1/storage/uploads/upl_1",
              operation: "upload.append",
              headers: {},
              timeout: 0,
              signal,
            });
      const ended = assert.rejects(
        sent,
        (error) => error === reason,
        `${kind}, ${turns} turns`,
      );
      for (let i = 0; i < turns; i++) {
        await Promise.resolve();
      }
      controller.abort(reason);
      await ended;
    }
  }
});
