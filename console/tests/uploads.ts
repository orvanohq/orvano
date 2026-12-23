import type { Page, Request, Route } from "@playwright/test";

import type { StoredFile } from "@orvano/management";

import { storedFile } from "./storage";

const sizeHeader = "x-test-size";

const sizeOf = (request: Request) =>
  Number(
    request.headers()[sizeHeader] ?? request.postDataBuffer()?.length ?? 0,
  );

/** One tus upload the mock holds. */
export type MockUpload = {
  id: string;
  name: string;
  length: number;
  offset: number;
  deleted: boolean;
  file: StoredFile | null;
};

/** A request the mock saw, with the headers that matter. */
export type Seen = {
  method: string;
  path: string;
  headers: Record<string, string>;
  bytes: number;
};

/**
 * A tus server for the console tests (spec 0045 on the management routes): create, append, head, cancel and
 * `bucket_upload.get`, plus the one request upload. Hooks let a test hold, fail or slow a request.
 */
export class TusMock {
  readonly uploads = new Map<string, MockUpload>();
  readonly seen: Seen[] = [];
  private count = 0;
  /** Answers a request itself when it returns true (after fulfilling `route`). */
  hook: (
    route: Route,
    request: Request,
    upload?: MockUpload,
  ) => Promise<boolean> = async () => false;
  /** How long each append takes, in milliseconds. */
  appendDelay = 0;

  constructor(readonly bucket = "photos") {}

  async install(page: Page) {
    const base = `**/v1/storage/buckets/${this.bucket}`;
    // Playwright's WebKit does not give a test the bytes of a file part, so the page says how many it sends.
    await page.addInitScript((header) => {
      const send = window.fetch;
      window.fetch = (input, init) => {
        if (init?.body instanceof Blob) {
          const headers = new Headers(init.headers);
          headers.set(header, String(init.body.size));
          return send(input, { ...init, headers });
        }
        return send(input, init);
      };
    }, sizeHeader);
    await page.route(`${base}/uploads**`, (route) => this.tus(route));
    await page.route(`${base}/files`, (route) => this.oneRequest(route));
  }

  /** The requests for a method, in order. */
  of(method: string) {
    return this.seen.filter((s) => s.method === method);
  }

  /** Plants an open upload, as if a page before a reload had made it. */
  plant(name: string, length: number, offset: number): MockUpload {
    this.count += 1;
    const upload: MockUpload = {
      id: `upl_planted${this.count}`,
      name,
      length,
      offset,
      deleted: false,
      file: null,
    };
    this.uploads.set(upload.id, upload);
    return upload;
  }

  pathOf(upload: MockUpload) {
    return `/v1/storage/buckets/${this.bucket}/uploads/${upload.id}`;
  }

  private record(request: Request) {
    const url = new URL(request.url());
    this.seen.push({
      method: request.method(),
      path: url.pathname,
      headers: request.headers(),
      bytes: sizeOf(request),
    });
  }

  private async tus(route: Route) {
    const request = route.request();
    this.record(request);
    const url = new URL(request.url());
    const id = url.pathname.split("/").pop() ?? "";
    const upload = this.uploads.get(id);
    if (await this.hook(route, request, upload)) {
      return;
    }
    const method = request.method();
    const tusHeaders = { "Tus-Resumable": "1.0.0" };
    if (method === "POST") {
      this.count += 1;
      const created: MockUpload = {
        id: `upl_mock${this.count}`,
        name: decodeName(request.headers()["upload-metadata"] ?? ""),
        length: Number(request.headers()["upload-length"]),
        offset: 0,
        deleted: false,
        file: null,
      };
      this.uploads.set(created.id, created);
      await route.fulfill({
        status: 201,
        headers: {
          ...tusHeaders,
          Location: this.pathOf(created),
          "Upload-Offset": "0",
        },
      });
      return;
    }
    if (!upload || upload.deleted) {
      await route.fulfill({
        status: 404,
        headers: { "Content-Type": "application/problem+json" },
        body: JSON.stringify({
          status: 404,
          code: "storage.upload_not_found",
          title: "",
          detail: "No such upload.",
          hint: "",
        }),
      });
      return;
    }
    if (method === "HEAD") {
      await route.fulfill({
        status: 200,
        headers: {
          ...tusHeaders,
          "Upload-Offset": String(upload.offset),
          "Upload-Length": String(upload.length),
          "Cache-Control": "no-store",
          ...(upload.file ? { "Orvano-File-Id": upload.file.id } : {}),
        },
      });
      return;
    }
    if (method === "PATCH") {
      if (this.appendDelay > 0) {
        await new Promise((r) => setTimeout(r, this.appendDelay));
      }
      const bytes = sizeOf(request);
      // Like the server: the chunk lands at the offset it names, so a chunk whose client gave up still counts once.
      upload.offset = Math.min(
        upload.length,
        Number(request.headers()["upload-offset"]) + bytes,
      );
      if (upload.offset >= upload.length) {
        upload.file = storedFile(upload.name, { size: upload.length });
      }
      // The page may have aborted this chunk (Pause): then there is nobody to answer.
      await route
        .fulfill({
          status: 204,
          headers: {
            ...tusHeaders,
            "Upload-Offset": String(upload.offset),
            ...(upload.file ? { "Orvano-File-Id": upload.file.id } : {}),
          },
        })
        .catch(() => undefined);
      return;
    }
    if (method === "DELETE") {
      upload.deleted = true;
      await route.fulfill({ status: 204, headers: tusHeaders });
      return;
    }
    // GET: bucket_upload.get
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        id: upload.id,
        bucket: this.bucket,
        bucket_id: "bkt_01jf8k2m4q0000000000000000",
        name: upload.name,
        length: upload.length,
        offset: upload.offset,
        expires_at: "2026-12-11T12:00:00.000000Z",
        created_at: "2026-12-10T12:00:00.000000Z",
        file: upload.file,
      }),
    });
  }

  /** `bucket_file.upload` in one request: answers the stored file, named by the form's `name` part. */
  private async oneRequest(route: Route) {
    const request = route.request();
    if (request.method() !== "POST") {
      await route.fallback();
      return;
    }
    this.record(request);
    if (await this.hook(route, request)) {
      return;
    }
    const body = request.postDataBuffer()?.toString("latin1") ?? "";
    const name = /name="name"\r\n\r\n([^\r]*)/.exec(body)?.[1] ?? "blob";
    await route.fulfill({
      status: 201,
      contentType: "application/json",
      headers: { Location: `/v1/storage/buckets/${this.bucket}/files/fil_x` },
      body: JSON.stringify(
        storedFile(Buffer.from(name, "latin1").toString("utf8")),
      ),
    });
  }
}

function decodeName(metadata: string) {
  for (const pair of metadata.split(",")) {
    const [key, value] = pair.trim().split(" ");
    if (key === "name" && value) {
      return Buffer.from(value, "base64").toString("utf8");
    }
  }
  return "blob";
}

/** A file of `size` bytes for `setInputFiles`. */
export function bytes(
  name: string,
  size: number,
  mimeType = "application/octet-stream",
) {
  return { name, mimeType, buffer: Buffer.alloc(size, 7) };
}
