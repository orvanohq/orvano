import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import { expect, page as apiPage, signedIn, test } from "./fixtures";
import { hydrated } from "./helpers";
import {
  answerBucket,
  bucket,
  fileEntry,
  filesPath,
  folder,
  storagePath,
  storedFile,
} from "./storage";
import { bytes, TusMock } from "./uploads";

/** A 1 by 1 PNG. */
const png = Buffer.from(
  "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==",
  "base64",
);
const base = "http://localhost:3100";

async function axe(page: Page) {
  const results = await new AxeBuilder({ page })
    .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"])
    .analyze();
  expect(
    results.violations.map((v) => ({
      id: v.id,
      nodes: v.nodes.map((n) => n.target),
    })),
  ).toEqual([]);
}

const cat = storedFile("cat.png", { size: 2_500_000 });
const notes = storedFile("notes.txt", { mime_type: "text/plain", size: 20 });
const zip = storedFile("archive.zip", { mime_type: "application/zip" });
const entries = [
  folder("albums/"),
  fileEntry(cat, "", {
    url: `${base}/img/cat-thumb.webp?sig=t`,
    expires_at: "2099-01-01T00:00:00.000000Z",
  }),
  fileEntry(notes),
  fileEntry(zip),
];

/** The bucket with a folder, an image (with a thumbnail), a text file and a zip; the sheet answers for each file. */
async function fill(page: Page, api: Parameters<typeof answerBucket>[0]) {
  answerBucket(
    api,
    bucket("photos", {
      rules: { read: ["users"], create: ["owner"], update: [], delete: [] },
    }),
    entries,
  );
  for (const file of [cat, notes, zip]) {
    api.set(`GET /v1/storage/buckets/photos/files/${file.id}`, {
      status: 200,
      body: file,
    });
  }
  api.set(`GET /v1/storage/buckets/photos/files/${cat.id}/url`, {
    status: 200,
    body: {
      url: `${base}/img/cat.webp?sig=s`,
      expires_at: "2026-12-10T13:00:00.000000Z",
    },
  });
  await page.route(`${base}/img/**`, (route) =>
    route.fulfill({ status: 200, contentType: "image/png", body: png }),
  );
  await page.route(
    `**/v1/storage/buckets/photos/files/${notes.id}/content*`,
    (route) =>
      route.fulfill({
        status: 200,
        contentType: "application/octet-stream",
        body: "Hello from notes.",
      }),
  );
}

const asViewer = (api: Parameters<typeof answerBucket>[0]) =>
  api.set("GET /v1/account/session", {
    status: 200,
    body: { ...signedIn, role: "viewer" },
  });

for (const colorScheme of ["light", "dark"] as const) {
  test.describe(`storage axe in ${colorScheme} (spec 0052, AC-22)`, () => {
    test.beforeEach(async ({ page }) => {
      await page.emulateMedia({ colorScheme, reducedMotion: "reduce" });
    });

    test("the empty landing and the landing with buckets", async ({
      page,
      api,
    }) => {
      await page.goto(storagePath());
      await hydrated(page);
      await expect(
        page.getByRole("heading", { name: "No buckets yet" }),
      ).toBeVisible();
      await axe(page);

      api.set("GET /v1/storage/buckets", {
        status: 200,
        body: apiPage([bucket("photos"), bucket("avatars", { public: true })]),
      });
      await page.goto(storagePath());
      await hydrated(page);
      await expect(
        page.getByRole("link", { name: "avatars" }).first(),
      ).toBeVisible();
      await axe(page);
    });

    test("the list with a selection, the grid, and both delete dialogs", async ({
      page,
      api,
    }) => {
      await fill(page, api);
      await page.goto(filesPath());
      await hydrated(page);
      await expect(page.getByRole("link", { name: "cat.png" })).toBeVisible();
      await page.getByRole("checkbox", { name: "Select cat.png" }).check();
      await page.getByRole("checkbox", { name: "Select notes.txt" }).check();
      await axe(page);

      await page.getByRole("button", { name: "Delete selected" }).click();
      await expect(
        page.getByRole("dialog", { name: "Delete 2 files?" }),
      ).toBeVisible();
      await axe(page);
      await page.keyboard.press("Escape");

      await page
        .getByRole("button", { name: "Actions for archive.zip" })
        .click();
      await page.getByRole("menuitem", { name: "Delete" }).click();
      await expect(
        page.getByRole("dialog", { name: "Delete archive.zip?" }),
      ).toBeVisible();
      await axe(page);
      await page.keyboard.press("Escape");

      await page.getByRole("button", { name: "Grid" }).click();
      await expect(
        page.getByRole("list", { name: "Folders and files in photos/" }),
      ).toBeVisible();
      await axe(page);
    });

    test("the file sheet with an image, with text, and its Edit dialog", async ({
      page,
      api,
    }) => {
      await fill(page, api);
      await page.goto(filesPath("photos", "", `&file=${cat.id}`));
      await hydrated(page);
      await expect(
        page.getByRole("img", { name: "Preview of cat.png" }),
      ).toBeVisible();
      await axe(page);

      await page.getByRole("button", { name: "Edit" }).click();
      await expect(
        page.getByRole("dialog", { name: "Edit file" }),
      ).toBeVisible();
      await axe(page);
      await page.keyboard.press("Escape");

      await page.goto(filesPath("photos", "", `&file=${notes.id}`));
      await expect(
        page.getByRole("dialog").getByLabel("Text of notes.txt"),
      ).toHaveText("Hello from notes.");
      await axe(page);
    });

    test("the upload tray with uploading, failed and done files", async ({
      page,
      api,
    }) => {
      answerBucket(api);
      const tus = new TusMock();
      tus.hook = async (route, request) => {
        const body = request.postDataBuffer()?.toString("latin1") ?? "";
        if (body.includes("held.bin")) {
          return true; // never answered: stays uploading
        }
        if (body.includes("bad.bin")) {
          await route.fulfill({
            status: 415,
            contentType: "application/problem+json",
            body: JSON.stringify({
              status: 415,
              code: "storage.mime_type_not_allowed",
              title: "",
              detail: "This bucket takes images only.",
              hint: "",
            }),
          });
          return true;
        }
        return false;
      };
      await tus.install(page);
      await page.goto(filesPath());
      await hydrated(page);
      await page
        .locator('input[type="file"]')
        .first()
        .setInputFiles([
          bytes("good.bin", 3),
          bytes("bad.bin", 3),
          bytes("held.bin", 3),
        ]);
      const tray = page.getByRole("region", { name: "Uploads" });
      await expect(
        tray.getByRole("listitem").filter({ hasText: "good.bin" }),
      ).toContainText("Done");
      await expect(
        tray.getByRole("listitem").filter({ hasText: "bad.bin" }),
      ).toContainText("This bucket takes images only.");
      await expect(
        tray.getByRole("progressbar", { name: "Upload of held.bin" }),
      ).toBeVisible();
      await axe(page);
    });

    test("Settings, Rules and the Delete bucket dialog", async ({
      page,
      api,
    }) => {
      await fill(page, api);
      await page.goto(storagePath("settings/", "&bucket=photos"));
      await hydrated(page);
      await expect(page.getByLabel("Max file size")).toBeVisible();
      await axe(page);

      await page.getByRole("button", { name: "Delete bucket" }).click();
      await expect(
        page.getByRole("dialog", { name: "Delete photos?" }),
      ).toBeVisible();
      await axe(page);
      await page.keyboard.press("Escape");

      await page.goto(storagePath("rules/", "&bucket=photos"));
      await hydrated(page);
      await expect(page.getByRole("group", { name: "Read" })).toBeVisible();
      await axe(page);
    });

    test("the viewer's Files, sheet, Settings and Rules", async ({
      page,
      api,
    }) => {
      asViewer(api);
      await fill(page, api);
      await page.goto(filesPath());
      await expect(page.getByRole("link", { name: "cat.png" })).toBeVisible();
      await axe(page);

      await page.goto(filesPath("photos", "", `&file=${zip.id}`));
      await expect(page.getByRole("dialog")).toContainText(
        "No preview for this file type",
      );
      await axe(page);

      await page.goto(storagePath("settings/", "&bucket=photos"));
      await expect(
        page.getByText("A bucket's name never changes."),
      ).toBeVisible();
      await axe(page);

      await page.goto(storagePath("rules/", "&bucket=photos"));
      await expect(page.getByRole("group", { name: "Read" })).toBeVisible();
      await axe(page);
    });
  });
}
