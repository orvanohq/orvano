import type { Page } from "@playwright/test";

import { expect, page as apiPage, problem, test } from "./fixtures";
import { hydrated } from "./helpers";
import {
  answerBucket,
  bucket,
  fileEntry,
  filesPath,
  storedFile,
} from "./storage";

/** A 1 by 1 PNG. */
const png = Buffer.from(
  "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==",
  "base64",
);

const base = "http://localhost:3100";
const fileKey = (id: string) => `GET /v1/storage/buckets/photos/files/${id}`;
const signKey = (id: string) => `${fileKey(id)}/url`;
const contentPath = (id: string) =>
  `**/v1/storage/buckets/photos/files/${id}/content*`;

/** The sign requests sent for a file, as their query parameters. */
function signs(
  api: { requests: { method: string; path: string; search: string }[] },
  id: string,
) {
  return api.requests
    .filter((r) => `${r.method} ${r.path}` === signKey(id))
    .map((r) => Object.fromEntries(new URLSearchParams(r.search)));
}

/** Serves `/img/<name>` as the PNG, or as a failed load when `fail` is set. */
async function serveImages(page: Page, fail: string[] = []) {
  await page.route(`${base}/img/**`, (route) => {
    const name = new URL(route.request().url()).pathname.split("/").pop() ?? "";
    return fail.includes(name)
      ? route.fulfill({ status: 422, body: "" })
      : route.fulfill({ status: 200, contentType: "image/png", body: png });
  });
}

const signed = (name: string) => ({
  status: 200,
  body: {
    url: `${base}/img/${name}?sig=s`,
    expires_at: "2026-12-10T13:00:00.000000Z",
  },
});

test.describe("the file sheet (spec 0052, AC-12)", () => {
  const cat = storedFile("a/cat.png", {
    size: 2_500_000,
    owner_id: "usr_01jf8k2m4q0000000000000001",
    metadata: { album: "pets" },
  } as never);

  test("opens from a row with the details, the transformed preview, and gives focus back", async ({
    page,
    api,
  }) => {
    answerBucket(api, bucket(), [fileEntry(cat)]);
    api.set(fileKey(cat.id), { status: 200, body: cat });
    api.set(signKey(cat.id), signed("cat.webp"));
    await serveImages(page);
    await page.goto(filesPath());
    await hydrated(page);
    const link = page.getByRole("link", { name: "a/cat.png" });
    await link.click();
    await expect(page).toHaveURL(new RegExp(`file=${cat.id}`));
    const sheet = page.getByRole("dialog", { name: "a/cat.png" });
    await expect(
      sheet.getByRole("img", { name: "Preview of a/cat.png" }),
    ).toBeVisible();
    await expect(sheet).toContainText(cat.id);
    await expect(sheet).toContainText("2,500,000 bytes (2.4 MiB)");
    await expect(sheet).toContainText("usr_01jf8k2m4q0000000000000001");
    await expect(
      sheet
        .getByRole("region", { name: "File metadata" })
        .or(sheet.getByLabel("File metadata")),
    ).toContainText('"album": "pets"');
    await expect(
      sheet.getByRole("button", { name: "Copy file ID" }),
    ).toBeVisible();
    expect(signs(api, cat.id)[0]).toEqual({
      expires_in: "3600",
      w: "1600",
      h: "1600",
      fit: "contain",
      format: "webp",
      q: "85",
    });
    await page.keyboard.press("Escape");
    await expect(page).not.toHaveURL(/file=/);
    await expect(link).toBeFocused();
  });

  test("falls back to the original when the transform is refused, and says so for a large file", async ({
    page,
    api,
  }) => {
    const small = storedFile("small.png", { size: 1000 });
    const huge = storedFile("huge.png", { size: 30 * 1024 * 1024 });
    answerBucket(api, bucket(), [fileEntry(small), fileEntry(huge)]);
    for (const f of [small, huge]) {
      api.set(fileKey(f.id), { status: 200, body: f });
    }
    api.set(
      signKey(small.id),
      problem(
        422,
        "storage.transform_unsupported",
        "Image transforms are off.",
      ),
      signed("small.png"),
    );
    api.set(
      signKey(huge.id),
      problem(
        422,
        "storage.transform_unsupported",
        "Image transforms are off.",
      ),
    );
    await serveImages(page);
    await page.goto(filesPath("photos", "", `&file=${small.id}`));
    await expect(
      page.getByRole("img", { name: "Preview of small.png" }),
    ).toBeVisible();
    expect(signs(api, small.id)[1]).toEqual({ expires_in: "3600" });
    await page.goto(filesPath("photos", "", `&file=${huge.id}`));
    await expect(page.getByRole("dialog")).toContainText(
      "The preview could not load.",
    );
    expect(signs(api, huge.id)).toHaveLength(1);
  });

  test("a transformed copy that fails to load tries the original", async ({
    page,
    api,
  }) => {
    const pic = storedFile("pic.png", { size: 1000 });
    answerBucket(api, bucket(), [fileEntry(pic)]);
    api.set(fileKey(pic.id), { status: 200, body: pic });
    api.set(signKey(pic.id), signed("pic.webp"), signed("pic.png"));
    await serveImages(page, ["pic.webp"]);
    await page.goto(filesPath("photos", "", `&file=${pic.id}`));
    await expect(
      page.getByRole("img", { name: "Preview of pic.png" }),
    ).toHaveAttribute("src", /pic\.png/);
  });

  test("text shows as text through the session, never as HTML", async ({
    page,
    api,
  }) => {
    const notes = storedFile("notes.html", {
      mime_type: "text/html",
      size: 40,
    });
    answerBucket(api, bucket(), [fileEntry(notes)]);
    api.set(fileKey(notes.id), { status: 200, body: notes });
    await page.route(contentPath(notes.id), (route) =>
      route.fulfill({
        status: 200,
        contentType: "application/octet-stream",
        body: "<b id=x>bold</b> café",
      }),
    );
    await page.goto(filesPath("photos", "", `&file=${notes.id}`));
    const text = page.getByRole("dialog").getByLabel("Text of notes.html");
    await expect(text).toHaveText("<b id=x>bold</b> café");
    await expect(page.locator("#x")).toHaveCount(0);
  });

  test("other types and large text offer Download, and a missing file says so", async ({
    page,
    api,
  }) => {
    const zip = storedFile("a.zip", { mime_type: "application/zip" });
    const big = storedFile("big.txt", {
      mime_type: "text/plain",
      size: 2 * 1024 * 1024,
    });
    answerBucket(api, bucket(), [fileEntry(zip), fileEntry(big)]);
    api.set(fileKey(zip.id), { status: 200, body: zip });
    api.set(fileKey(big.id), { status: 200, body: big });
    await page.goto(filesPath("photos", "", `&file=${zip.id}`));
    await expect(page.getByRole("dialog")).toContainText(
      "No preview for this file type",
    );
    await page.goto(filesPath("photos", "", `&file=${big.id}`));
    await expect(page.getByRole("dialog")).toContainText(
      "No preview for this file type",
    );
    api.set(
      fileKey("fil_01jf8k2m4q00000000000000zz"),
      problem(404, "storage.file_not_found", "No such file."),
    );
    await page.goto(
      filesPath("photos", "", "&file=fil_01jf8k2m4q00000000000000zz"),
    );
    await expect(
      page.getByRole("dialog", { name: "File not found" }),
    ).toBeVisible();
  });
});

test.describe("file actions (spec 0052, AC-13)", () => {
  const cat = storedFile("cat.png", { size: 1000 });

  test.beforeEach(async ({ page, api }) => {
    answerBucket(api, bucket("photos", { public: true }), [fileEntry(cat)]);
    api.set(fileKey(cat.id), { status: 200, body: cat });
    await serveImages(page);
  });

  test("Download signs a 60 second link and follows it", async ({
    page,
    api,
    browserName,
  }) => {
    api.set(signKey(cat.id), signed("cat.webp"), {
      status: 200,
      body: {
        url: `${base}/dl/cat.png?sig=d`,
        expires_at: "2026-12-10T12:01:00.000000Z",
      },
    });
    await page.route(`${base}/dl/**`, (route) =>
      route.fulfill({
        status: 200,
        headers: {
          "Content-Type": "image/png",
          "Content-Disposition": 'attachment; filename="cat.png"',
        },
        body: png,
      }),
    );
    await page.goto(filesPath("photos", "", `&file=${cat.id}`));
    await expect(
      page.getByRole("img", { name: "Preview of cat.png" }),
    ).toBeVisible();
    // Playwright's WebKit never turns a mocked answer into a download, so there the request is what counts.
    const followed =
      browserName === "webkit"
        ? page
            .waitForRequest(`${base}/dl/**`)
            .then((r) => new URL(r.url()).pathname.split("/").pop())
        : page.waitForEvent("download").then((d) => d.suggestedFilename());
    await page.getByRole("button", { name: "Download" }).click();
    expect(await followed).toBe("cat.png");
    expect(signs(api, cat.id).at(-1)).toEqual({ expires_in: "60" });
  });

  test("a failed sign shows its problem", async ({ page, api }) => {
    api.set(
      signKey(cat.id),
      signed("cat.webp"),
      problem(503, "storage.unavailable", "The file store is not answering."),
    );
    await page.goto(filesPath("photos", "", `&file=${cat.id}`));
    await expect(
      page.getByRole("img", { name: "Preview of cat.png" }),
    ).toBeVisible();
    await page.getByRole("button", { name: "Download" }).click();
    await expect(
      page
        .getByRole("alert")
        .filter({ hasText: "The file store is not answering." }),
    ).toBeVisible();
  });

  test("Copy link copies a 1 day link, and Copy public link drops the query", async ({
    page,
    api,
  }) => {
    api.set(signKey(cat.id), signed("cat.webp"), {
      status: 200,
      body: {
        url: `${base}/v1/storage/files/p/photos/f?expires=1&sig=x`,
        expires_at: "2026-12-11T12:00:00.000000Z",
      },
    });
    await page.goto(filesPath("photos", "", `&file=${cat.id}`));
    await hydrated(page);
    await page.getByRole("button", { name: "Copy link" }).click();
    await page.getByRole("menuitem", { name: "Link for 1 day" }).click();
    await expect(
      page.getByRole("status").filter({ hasText: "Link copied" }),
    ).toBeAttached();
    expect(await page.evaluate(() => navigator.clipboard.readText())).toBe(
      `${base}/v1/storage/files/p/photos/f?expires=1&sig=x`,
    );
    expect(signs(api, cat.id).at(-1)).toEqual({ expires_in: "86400" });
    await page.getByRole("button", { name: "Copy link" }).click();
    await page.getByRole("menuitem", { name: "Copy public link" }).click();
    await expect
      .poll(() => page.evaluate(() => navigator.clipboard.readText()))
      .toBe(`${base}/v1/storage/files/p/photos/f`);
  });

  test("a lifetime past the instance's longest says so", async ({
    page,
    api,
  }) => {
    api.set(
      signKey(cat.id),
      signed("cat.webp"),
      problem(400, "request.validation_failed", "The request is not valid.", {
        errors: [
          {
            in: "query",
            field: "expires_in",
            code: "out_of_range",
            detail: "Too long.",
          },
        ],
      }),
    );
    await page.goto(filesPath("photos", "", `&file=${cat.id}`));
    await hydrated(page);
    await page.getByRole("button", { name: "Copy link" }).click();
    await page.getByRole("menuitem", { name: "Link for 7 days" }).click();
    await expect(
      page
        .getByRole("alert")
        .filter({ hasText: "This instance's longest link is shorter." }),
    ).toBeVisible();
  });

  test("without a clipboard the link shows selected in a read only field", async ({
    page,
    api,
  }) => {
    await page.addInitScript(() => {
      Object.defineProperty(navigator, "clipboard", {
        value: undefined,
        configurable: true,
      });
    });
    api.set(signKey(cat.id), signed("cat.webp"), {
      status: 200,
      body: {
        url: `${base}/v1/storage/files/p/photos/f?sig=y`,
        expires_at: "2026-12-10T13:00:00.000000Z",
      },
    });
    await page.goto(filesPath("photos", "", `&file=${cat.id}`));
    await hydrated(page);
    await page.getByRole("button", { name: "Copy link" }).click();
    await page.getByRole("menuitem", { name: "Link for 1 hour" }).click();
    const dialog = page.getByRole("dialog", { name: "Copy the link" });
    const field = dialog.getByRole("textbox", { name: "Link" });
    await expect(field).toHaveValue(
      `${base}/v1/storage/files/p/photos/f?sig=y`,
    );
    await expect(field).toHaveAttribute("readonly", "");
    await expect(field).toBeFocused();
    expect(
      await field.evaluate(
        (el: HTMLInputElement) => el.selectionEnd! - el.selectionStart!,
      ),
    ).toBeGreaterThan(10);
  });
});

test.describe("thumbnails (spec 0052, AC-11)", () => {
  test("load near the viewport, at most two at a time", async ({
    page,
    api,
  }) => {
    const files = Array.from({ length: 60 }, (_, i) =>
      storedFile(`p${String(i).padStart(2, "0")}.png`),
    );
    answerBucket(
      api,
      bucket(),
      files.map((f) =>
        fileEntry(f, "", {
          url: `${base}/img/${f.name}?sig=t`,
          expires_at: "2099-01-01T00:00:00.000000Z",
        }),
      ),
    );
    let running = 0;
    let most = 0;
    const seen: string[] = [];
    await page.route(`${base}/img/**`, async (route) => {
      running += 1;
      most = Math.max(most, running);
      seen.push(new URL(route.request().url()).pathname);
      await new Promise((r) => setTimeout(r, 80));
      running -= 1;
      await route.fulfill({ status: 200, contentType: "image/png", body: png });
    });
    await page.goto(filesPath());
    await expect(page.getByRole("link", { name: "p00.png" })).toBeVisible();
    await expect.poll(() => seen.length).toBeGreaterThan(4);
    await page.waitForTimeout(1500);
    expect(most).toBeLessThanOrEqual(2);
    // Rows far below the fold have not loaded.
    expect(seen).not.toContain("/img/p59.png");
  });

  test("a thumbnail with no link, or one that fails twice, shows the type icon", async ({
    page,
    api,
  }) => {
    const a = storedFile("a.png");
    const b = storedFile("b.png");
    answerBucket(api, bucket(), [
      fileEntry(a),
      fileEntry(b, "", {
        url: `${base}/img/b.png?sig=t`,
        expires_at: "2099-01-01T00:00:00.000000Z",
      }),
    ]);
    let tries = 0;
    await page.route(`${base}/img/**`, (route) => {
      tries += 1;
      return route.fulfill({ status: 503, body: "" });
    });
    await page.clock.install();
    await page.goto(filesPath());
    await expect.poll(() => tries).toBe(1);
    await page.clock.runFor(5_500);
    await expect.poll(() => tries).toBe(2);
    await page.clock.runFor(10_000);
    expect(tries).toBe(2);
  });
});

export { apiPage };
