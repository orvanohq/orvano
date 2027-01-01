// Resumable uploads (spec 0045, AC-20, AC-22): the mode choice, chunking, and the retry and resume rules, against a
// fake fetch.

import assert from "node:assert/strict";
import { test } from "node:test";

import { OrvanoApiError, OrvanoNetworkError } from "../../src/index.ts";
import { createAdminClient } from "../../src/server.ts";
import { createClient } from "../../src/index.ts";
import {
  isResumable,
  resumableThreshold,
  resumableUpload,
  uploadMetadata,
} from "../../src/core/resumable.ts";
import {
  FakeFetch,
  json,
  problem,
  project,
  tokens,
  url,
  type SeenRequest,
} from "./fake-fetch.ts";

const apiKey = "orv_sk_test_secret";
const kib = 1024;
const chunkSize = 256 * kib;
const uploads = `${url}/v1/storage/photos/uploads`;
const uploadId = "upl_01hzy0000000000000000000ab";
const location = `/v1/storage/photos/uploads/${uploadId}`;

const storedFile = {
  id: "fil_01hzy0000000000000000000ac",
  bucket: "photos",
  name: "big.bin",
  size: 0,
};

function admin(fake: FakeFetch) {
  return createAdminClient({ url, project, apiKey, fetch: fake.fetch });
}

function blob(size: number, type = "application/octet-stream"): Blob {
  const bytes = new Uint8Array(size);
  for (let i = 0; i < size; i++) {
    bytes[i] = i % 251;
  }
  return new Blob([bytes], { type });
}

/** A `204` tus answer with these headers. */
function tus(headers: Record<string, string>, status = 204): Response {
  return new Response(null, {
    status,
    headers: { "Tus-Resumable": "1.0.0", ...headers },
  });
}

function created(): Response {
  return tus({ Location: location, "Upload-Offset": "0" }, 201);
}

function at(offset: number, finished = false): Response {
  return tus({
    "Upload-Offset": String(offset),
    ...(finished ? { "Orvano-File-Id": storedFile.id } : {}),
  });
}

function head(offset: number, length: number): Response {
  return new Response(null, {
    status: 200,
    headers: {
      "Tus-Resumable": "1.0.0",
      "Upload-Offset": String(offset),
      "Upload-Length": String(length),
    },
  });
}

function finished(size: number): Response {
  return json(200, {
    id: uploadId,
    bucket: "photos",
    offset: size,
    length: size,
    file: { ...storedFile, size },
  });
}

/** The offset and byte count of each `PATCH` the fake saw. */
function patches(fake: FakeFetch): string[] {
  return fake.requests
    .filter((r) => r.method === "PATCH")
    .map((r) => r.headers["upload-offset"]!);
}

/** A handler that checks a PATCH's body size, then answers the next offset. */
function chunk(offset: number, size: number, done = false) {
  return async (request: SeenRequest): Promise<Response> => {
    assert.equal(request.method, "PATCH");
    assert.equal(request.headers["upload-offset"], String(offset));
    assert.equal(
      request.headers["content-type"],
      "application/offset+octet-stream",
    );
    assert.equal(request.headers["tus-resumable"], "1.0.0");
    assert.equal(request.rawBody?.size, size);
    return at(offset + size, done);
  };
}

test("a small file uploads in one multipart request", async () => {
  const fake = new FakeFetch(json(201, { ...storedFile, size: 10 }));
  const file = await admin(fake).file.upload("photos", { file: blob(10) });
  assert.equal(file.size, 10);
  assert.ok(fake.only.form instanceof FormData);
});

test("a file above 10 MiB goes over tus in auto mode, and never with resumable never", async () => {
  const size = resumableThreshold + 1;
  const fake = new FakeFetch(json(201, { ...storedFile, size }));
  await admin(fake).file.upload(
    "photos",
    { file: blob(size) },
    { resumable: "never" },
  );
  assert.ok(fake.only.form instanceof FormData);

  const tusFake = new FakeFetch(created(), at(size, true), finished(size));
  await admin(tusFake).file.upload(
    "photos",
    { file: blob(size) },
    { chunkSize: 100 * 1024 * 1024 },
  );
  assert.equal(tusFake.requests[0]!.method, "POST");
  assert.equal(tusFake.requests[0]!.url, uploads);
});

test("the options are checked", async () => {
  const fake = new FakeFetch();
  await assert.rejects(
    admin(fake).file.upload(
      "photos",
      { file: blob(10) },
      { resumable: "sometimes" as "auto" },
    ),
    /resumable/,
  );
  await assert.rejects(
    admin(fake).file.upload(
      "photos",
      { file: blob(10) },
      { resumable: "always", chunkSize: 1000 },
    ),
    /chunkSize/,
  );
  assert.equal(fake.requests.length, 0);
});

test("a tus upload creates, sends every chunk in order, reports progress and answers the file", async () => {
  const size = chunkSize * 2 + 1000;
  const fake = new FakeFetch(
    (request) => {
      assert.equal(request.method, "POST");
      assert.equal(request.headers["upload-length"], String(size));
      assert.equal(request.headers["tus-resumable"], "1.0.0");
      assert.equal(request.headers["orvano-project"], project);
      assert.equal(request.headers["authorization"], `Bearer ${apiKey}`);
      assert.equal(request.headers["idempotency-key"], undefined);
      assert.equal(
        request.headers["upload-metadata"],
        uploadMetadata({
          name: "big.bin",
          filetype: "image/png",
          metadata: JSON.stringify({ album: "trip" }),
        }),
      );
      return created();
    },
    chunk(0, chunkSize),
    chunk(chunkSize, chunkSize),
    chunk(chunkSize * 2, 1000, true),
    (request) => {
      assert.equal(request.method, "GET");
      assert.equal(request.url, `${url}${location}`);
      return finished(size);
    },
  );
  const progress: number[] = [];
  const addresses: string[] = [];
  const file = await admin(fake).file.upload(
    "photos",
    {
      file: blob(size, "image/png"),
      name: "big.bin",
      metadata: { album: "trip" },
    },
    {
      resumable: "always",
      chunkSize,
      onProgress: (p) => progress.push(p.sent),
      onUploadCreated: (address) => addresses.push(address),
    },
  );
  assert.equal(file.size, size);
  assert.deepEqual(progress, [0, chunkSize, chunkSize * 2, size]);
  assert.deepEqual(addresses, [location]);
});

test("a dropped connection asks HEAD and resumes from the stored offset", async () => {
  const size = chunkSize * 2;
  const fake = new FakeFetch(
    created(),
    new TypeError("fetch failed"),
    head(1000, size),
    chunk(1000, chunkSize),
    chunk(1000 + chunkSize, chunkSize - 1000, true),
    finished(size),
  );
  const file = await admin(fake).file.upload(
    "photos",
    { file: blob(size) },
    { resumable: "always", chunkSize },
  );
  assert.equal(file.size, size);
  assert.deepEqual(patches(fake), ["0", "1000", String(1000 + chunkSize)]);
});

test("an offset mismatch, a busy upload and a 503 resume; Retry-After is honoured", async () => {
  const size = chunkSize;
  for (const refusal of [
    problem(
      409,
      "storage.upload_offset_mismatch",
      {},
      { "Upload-Offset": "10" },
    ),
    problem(423, "storage.upload_busy", {}, { "Retry-After": "0" }),
    problem(503, "storage.unavailable"),
  ]) {
    const fake = new FakeFetch(
      created(),
      refusal,
      head(10, size),
      chunk(10, size - 10, true),
      finished(size),
    );
    await admin(fake).file.upload(
      "photos",
      { file: blob(size) },
      { resumable: "always", chunkSize },
    );
    assert.deepEqual(patches(fake), ["0", "10"]);
  }
});

test("a refusal that is not about the connection throws at once", async () => {
  const fake = new FakeFetch(created(), problem(413, "storage.file_too_large"));
  await assert.rejects(
    admin(fake).file.upload(
      "photos",
      { file: blob(chunkSize) },
      { resumable: "always", chunkSize },
    ),
    (error) =>
      error instanceof OrvanoApiError &&
      error.code === "storage.file_too_large",
  );
  assert.equal(fake.requests.length, 2);
});

test("a create refusal throws with its problem", async () => {
  const fake = new FakeFetch(problem(409, "storage.upload_limit_reached"));
  await assert.rejects(
    admin(fake).file.upload(
      "photos",
      { file: blob(10) },
      { resumable: "always" },
    ),
    (error) =>
      error instanceof OrvanoApiError &&
      error.code === "storage.upload_limit_reached",
  );
});

test("a finished upload whose answer was lost reads upload.get", async () => {
  const size = chunkSize;
  const fake2 = new FakeFetch(
    created(),
    problem(
      409,
      "storage.upload_finished",
      {},
      { "Upload-Offset": String(size) },
    ),
    finished(size),
  );
  const file = await admin(fake2).file.upload(
    "photos",
    { file: blob(size) },
    { resumable: "always", chunkSize },
  );
  assert.equal(file.size, size);
  assert.deepEqual(
    fake2.requests.map((r) => r.method),
    ["POST", "PATCH", "GET"],
  );
});

test("a HEAD that answers the full length goes straight to upload.get", async () => {
  const size = chunkSize;
  const fake = new FakeFetch(
    created(),
    new TypeError("fetch failed"),
    head(size, size),
    finished(size),
  );
  await admin(fake).file.upload(
    "photos",
    { file: blob(size) },
    { resumable: "always", chunkSize },
  );
  assert.deepEqual(
    fake.requests.map((r) => r.method),
    ["POST", "PATCH", "HEAD", "GET"],
  );
});

test("an upload gone at HEAD starts again from the first byte, once", async () => {
  const size = chunkSize;
  const fake = new FakeFetch(
    created(),
    new TypeError("fetch failed"),
    new Response(null, { status: 404 }),
    created(),
    chunk(0, size, true),
    finished(size),
  );
  await admin(fake).file.upload(
    "photos",
    { file: blob(size) },
    { resumable: "always", chunkSize },
  );
  assert.deepEqual(
    fake.requests.map((r) => r.method),
    ["POST", "PATCH", "HEAD", "POST", "PATCH", "GET"],
  );

  const twice = new FakeFetch(
    created(),
    new TypeError("fetch failed"),
    new Response(null, { status: 404 }),
    created(),
    new TypeError("fetch failed"),
    new Response(null, { status: 404 }),
  );
  await assert.rejects(
    admin(twice).file.upload(
      "photos",
      { file: blob(size) },
      { resumable: "always", chunkSize },
    ),
    (error) =>
      error instanceof OrvanoApiError &&
      error.code === "storage.upload_not_found",
  );
});

test("uploadUrl continues an open upload of the same size, and starts anew otherwise", async () => {
  const size = chunkSize;
  const fake = new FakeFetch(
    (request) => {
      assert.equal(request.method, "HEAD");
      assert.equal(request.url, `${url}${location}`);
      return head(100, size);
    },
    chunk(100, size - 100, true),
    finished(size),
  );
  await admin(fake).file.upload(
    "photos",
    { file: blob(size) },
    { resumable: "always", chunkSize, uploadUrl: location },
  );
  assert.equal(fake.requests.length, 3);

  // Another length, a 404 or another bucket's address: a new upload.
  const other = new FakeFetch(
    head(100, size + 1),
    created(),
    chunk(0, size, true),
    finished(size),
  );
  await admin(other).file.upload(
    "photos",
    { file: blob(size) },
    { resumable: "always", chunkSize, uploadUrl: location },
  );
  assert.deepEqual(
    other.requests.map((r) => r.method),
    ["HEAD", "POST", "PATCH", "GET"],
  );

  const elsewhere = new FakeFetch(
    created(),
    chunk(0, size, true),
    finished(size),
  );
  await admin(elsewhere).file.upload(
    "photos",
    { file: blob(size) },
    {
      resumable: "always",
      chunkSize,
      uploadUrl: `/v1/storage/videos/uploads/${uploadId}`,
    },
  );
  assert.equal(elsewhere.requests[0]!.method, "POST");
});

test("an abort stops the upload and leaves it on the server", async () => {
  const controller = new AbortController();
  const fake = new FakeFetch(created(), () => {
    setTimeout(() => {
      controller.abort(new Error("stopped"));
    }, 0);
    return "hang";
  });
  await assert.rejects(
    admin(fake).file.upload(
      "photos",
      { file: blob(chunkSize * 2) },
      { resumable: "always", chunkSize, signal: controller.signal },
    ),
    /stopped/,
  );
  assert.ok(!fake.requests.some((r) => r.method === "DELETE"));
});

test("a user client with no session uploads in one request, even above the threshold", async () => {
  const size = resumableThreshold + 1;
  const fake = new FakeFetch(json(201, { ...storedFile, size }));
  const client = createClient({ url, project, fetch: fake.fetch });
  await client.file.upload("photos", { file: blob(size) });
  assert.ok(fake.only.form instanceof FormData);
  client.dispose();
});

test("only network errors, 5xx but 501, offset mismatches, 423 and 429 resume", () => {
  const api = (status: number, code = "x.y") =>
    new OrvanoApiError({
      status,
      code,
      title: "",
      detail: "",
      hint: "",
      docsUrl: null,
      requestId: null,
      errors: [],
      retryAfter: null,
      operation: "upload.append",
    });
  assert.ok(isResumable(new OrvanoNetworkError("upload.append", false, null)));
  assert.ok(isResumable(api(503)));
  assert.ok(isResumable(api(500)));
  assert.ok(!isResumable(api(501)));
  assert.ok(isResumable(api(423)));
  assert.ok(isResumable(api(429)));
  assert.ok(isResumable(api(409, "storage.upload_offset_mismatch")));
  assert.ok(!isResumable(api(409, "storage.upload_finished")));
  assert.ok(!isResumable(api(413)));
  assert.ok(!isResumable(api(404)));
});

test("an upload stays with the user who started it", async () => {
  const size = chunkSize * 2;
  const signIn = { email: "a@example.com", password: "correct horse battery" };
  for (const failing of [true, false]) {
    const fake = new FakeFetch(json(200, tokens({ user: "usr_a" })));
    const client = createClient({
      url,
      project,
      fetch: fake.fetch,
      storage: null,
    });
    await client.auth.signInWithPassword(signIn);
    fake.push(created(), async () => {
      // Another user signs in while the first chunk is on its way.
      fake.push(json(200, tokens({ user: "usr_b" })));
      await client.auth.signInWithPassword(signIn);
      return failing ? problem(503, "storage.unavailable") : at(chunkSize);
    });
    await assert.rejects(
      client.file.upload(
        "photos",
        { file: blob(size) },
        { resumable: "always", chunkSize },
      ),
      failing
        ? { name: "OrvanoApiError", code: "storage.unavailable" }
        : { name: "OrvanoError", code: "sdk.user_changed" },
    );
    assert.deepEqual(
      fake.requests.map((r) => r.method),
      ["POST", "POST", "PATCH", "POST"],
    );
  }
});

test("the waits start over when HEAD shows more bytes arrived", async () => {
  // Every connection drops after 32 KiB, so no PATCH is ever answered.
  const size = chunkSize;
  const step = 32 * kib;
  const waited: number[] = [];
  let stored = 0;
  const file = await resumableUpload(
    {
      send: (request) => {
        const answer = (headers: Record<string, string>) =>
          Promise.resolve({
            status: 204,
            headers: new Headers(headers),
            body: undefined,
          });
        if (request.method === "POST") {
          return answer({ Location: location });
        }
        if (request.method === "HEAD") {
          return answer({ "Upload-Offset": String(stored) });
        }
        assert.equal(request.headers["Upload-Offset"], String(stored));
        stored += step;
        return Promise.reject(
          new OrvanoNetworkError("upload.append", false, null),
        );
      },
      get: () => Promise.resolve({ file: { size } }),
      timeout: 0,
      uploadsPath: "/v1/storage/photos/uploads",
      prefix: "upload",
      wait: (ms) => {
        waited.push(ms);
        return Promise.resolve();
      },
    },
    { file: blob(size) },
    { chunkSize },
  );
  assert.equal(file.size, size);
  assert.deepEqual(waited, [0, 0, 0, 0, 0, 0, 0, 0]);
});

test("the first request is sent again after the waits of a chunk, and a refused one is not", async () => {
  const offline = new TypeError("fetch failed");
  const size = chunkSize;
  const upload = (fake: FakeFetch, uploadUrl?: string) =>
    admin(fake).file.upload(
      "photos",
      { file: blob(size) },
      { resumable: "always", chunkSize, uploadUrl },
    );

  const creating = new FakeFetch(
    offline,
    created(),
    at(size, true),
    finished(size),
  );
  assert.equal((await upload(creating)).size, size);
  assert.deepEqual(
    creating.requests.map((r) => r.method),
    ["POST", "POST", "PATCH", "GET"],
  );

  const continuing = new FakeFetch(
    tus({}, 503),
    head(0, size),
    at(size, true),
    finished(size),
  );
  assert.equal((await upload(continuing, location)).size, size);
  assert.deepEqual(
    continuing.requests.map((r) => r.method),
    ["HEAD", "HEAD", "PATCH", "GET"],
  );

  const refused = new FakeFetch(tus({}, 403));
  await assert.rejects(upload(refused, location), { status: 403 });
  assert.equal(refused.requests.length, 1);
});

test("the first request gives up after the last wait", async () => {
  const waited: number[] = [];
  await assert.rejects(
    resumableUpload(
      {
        send: () =>
          Promise.reject(new OrvanoNetworkError("upload.create", false, null)),
        get: () => Promise.reject(new Error("not reached")),
        timeout: 0,
        uploadsPath: "/v1/storage/photos/uploads",
        prefix: "upload",
        wait: (ms) => {
          waited.push(ms);
          return Promise.resolve();
        },
      },
      { file: blob(chunkSize) },
      { chunkSize },
    ),
    OrvanoNetworkError,
  );
  assert.deepEqual(waited, [0, 1_000, 3_000, 5_000, 10_000, 20_000]);
});
