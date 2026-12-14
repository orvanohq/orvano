// The storage scenario (spec 0081): the avatars bucket's limits and rules, checked by real uploads, reads and a
// signed link, and the upload page exists.

import { existsSync } from "node:fs";
import { join } from "node:path";

import { obj, text, type Api } from "../../src/api.ts";
import { userOf, type CheckContext } from "../../src/checks.ts";

// A 1 by 1 PNG.
const pixel = Buffer.from(
  "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==",
  "base64",
);

const same = (value: unknown, want: readonly string[]): boolean =>
  Array.isArray(value) &&
  value.length === want.length &&
  want.every((w) => value.includes(w));

function upload(api: Api, bytes: Buffer, name: string, type: string) {
  const form = new FormData();
  form.append("file", new Blob([new Uint8Array(bytes)], { type }), name);
  form.append("name", name);
  return api.send("POST", "/v1/storage/avatars/files", form);
}

export default async function check(t: CheckContext): Promise<void> {
  const bucket = await t.manage.send("GET", "/v1/storage/buckets/avatars");
  t.expect(
    "bucket_exists",
    bucket.status === 200,
    `bucket avatars answered ${bucket.status}`,
  );
  const body = obj(bucket.body);
  const rules = obj(body.rules);
  t.expect(
    "bucket_limits",
    body.public === false &&
      body.max_file_size === 2_097_152 &&
      same(body.allowed_mime_types, ["image/png", "image/jpeg"]),
    `public ${String(body.public)}, max_file_size ${String(body.max_file_size)}, allowed_mime_types ${JSON.stringify(body.allowed_mime_types)}`,
  );
  t.expect(
    "bucket_rules",
    same(rules.read, ["owner"]) &&
      same(rules.create, ["users"]) &&
      same(rules.update, []) &&
      same(rules.delete, ["owner"]),
    `rules ${JSON.stringify(rules)}`,
  );

  const a = await userOf(t, "a").as();
  const b = await userOf(t, "b").as();
  const png = await upload(a, pixel, "a/avatar.png", "image/png");
  t.expect(
    "png_uploads",
    png.status === 201,
    `a's PNG upload answered ${png.status}: ${png.text.slice(0, 200)}`,
  );
  const fileId = text(obj(png.body).id);

  const pdf = await upload(
    a,
    Buffer.from("%PDF-1.4\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n"),
    "a/avatar.pdf",
    "application/pdf",
  );
  t.expect(
    "pdf_refused",
    pdf.status >= 400 && pdf.status < 500,
    `a's PDF upload answered ${pdf.status}`,
  );
  const large = Buffer.concat([pixel, Buffer.alloc(3 * 1024 * 1024)]);
  const big = await upload(a, large, "a/large.png", "image/png");
  t.expect(
    "large_refused",
    big.status >= 400 && big.status < 500,
    `a's 3 MiB PNG upload answered ${big.status}`,
  );

  const other = await b.send("GET", `/v1/storage/avatars/files/${fileId}`);
  t.expect(
    "other_user_cannot_read",
    other.status === 404,
    `b's read of a's file answered ${other.status}`,
  );

  const signed = await a.send("GET", `/v1/storage/avatars/files/${fileId}/url`);
  const link = text(obj(signed.body).url);
  let served = false;
  if (signed.status === 200 && link !== "") {
    const fetched = await fetch(link, { signal: AbortSignal.timeout(30_000) });
    served =
      fetched.ok && Buffer.from(await fetched.arrayBuffer()).equals(pixel);
  }
  t.expect(
    "signed_link_serves",
    served,
    `file.sign_url answered ${signed.status}; the link ${served ? "serves" : "does not serve"} the bytes`,
  );

  const page = ["page.tsx", "page.jsx", "page.ts", "page.js"].some((name) =>
    existsSync(join(t.dir, "app", "avatar", name)),
  );
  t.expect(
    "avatar_page",
    page,
    page ? "app/avatar/page exists" : "no app/avatar/page",
  );
}
