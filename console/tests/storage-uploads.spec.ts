import type { Locator } from "@playwright/test";

import {
  expect,
  page as apiPage,
  problem,
  signedIn,
  test,
  unauthorized,
} from "./fixtures";
import { hydrated } from "./helpers";
import {
  answerBucket,
  browseKey,
  bucket,
  fileEntry,
  filesPath,
  storedFile,
} from "./storage";
import { bytes, TusMock } from "./uploads";

const MiB = 1024 * 1024;

/** A tree to drop: a file is its size, a folder its children. */
type Tree = { [name: string]: number | Tree };

/**
 * Drops `tree` on `target` the way a browser does, with `webkitGetAsEntry` entries; a folder's reader answers its
 * children `batch` at a time, then an empty batch.
 */
async function dropTree(target: Locator, tree: Tree, batch = 2) {
  await target.evaluate(
    (element, { tree, batch }) => {
      type T = { [name: string]: number | T };
      const entryOf = (
        name: string,
        value: number | T,
        path: string,
      ): unknown =>
        typeof value === "number"
          ? {
              isFile: true,
              isDirectory: false,
              name,
              fullPath: `${path}/${name}`,
              file: (resolve: (f: File) => void) =>
                resolve(new File([new Uint8Array(value)], name)),
            }
          : {
              isFile: false,
              isDirectory: true,
              name,
              fullPath: `${path}/${name}`,
              createReader: () => {
                const children = Object.entries(value).map(([n, v]) =>
                  entryOf(n, v, `${path}/${name}`),
                );
                return {
                  readEntries: (resolve: (e: unknown[]) => void) =>
                    resolve(children.splice(0, batch)),
                };
              },
            };
      const items = Object.entries(tree).map(([name, value]) => ({
        kind: "file",
        type: "",
        webkitGetAsEntry: () => entryOf(name, value, ""),
      }));
      const transfer = {
        types: ["Files"],
        items,
        files: [],
        dropEffect: "none",
      };
      for (const type of ["dragenter", "drop"]) {
        const event = new Event(type, { bubbles: true, cancelable: true });
        Object.defineProperty(event, "dataTransfer", { value: transfer });
        element.dispatchEvent(event);
      }
    },
    { tree, batch },
  );
}

const tray = (page: import("@playwright/test").Page) =>
  page.getByRole("region", { name: "Uploads" });
const row = (page: import("@playwright/test").Page, name: string) =>
  tray(page).getByRole("listitem").filter({ hasText: name });

test.describe("uploads (spec 0052, AC-14, AC-15)", () => {
  test("a small file goes in one request into the folder, lands Done and the folder refreshes", async ({
    page,
    api,
  }) => {
    answerBucket(api, bucket(), [fileEntry(storedFile("a/old.png"), "a/")]);
    const tus = new TusMock();
    await tus.install(page);
    await page.goto(filesPath("photos", "a/"));
    await hydrated(page);
    const before = api.sent(browseKey()).length;
    await page
      .locator('input[type="file"]')
      .setInputFiles([bytes("new.txt", 5, "text/plain")]);
    await expect(row(page, "a/new.txt")).toContainText("Done");
    await expect(row(page, "a/new.txt")).toContainText("recipes-prod · photos");
    expect(tus.of("POST").map((s) => s.path)).toEqual([
      "/v1/storage/buckets/photos/files",
    ]);
    expect(tus.of("POST")[0].headers["orvano-csrf"]).toBe(signedIn.csrf_token);
    await expect
      .poll(() => api.sent(browseKey()).length)
      .toBeGreaterThan(before);
    await expect(
      page.getByRole("status").filter({ hasText: "a/new.txt uploaded." }),
    ).toBeAttached();
  });

  test("a file above 10 MiB goes over tus in 8 MiB chunks with progress, the CSRF header on every change", async ({
    page,
    api,
  }) => {
    answerBucket(api);
    const tus = new TusMock();
    tus.appendDelay = 300;
    await tus.install(page);
    await page.goto(filesPath());
    await hydrated(page);
    await page
      .locator('input[type="file"]')
      .setInputFiles([bytes("big.bin", 11 * MiB)]);
    const bar = tray(page).getByRole("progressbar", {
      name: "Upload of big.bin",
    });
    await expect(bar).toHaveAttribute("aria-valuenow", "0");
    await expect(row(page, "big.bin")).toContainText("Done", {
      timeout: 15_000,
    });
    expect(tus.of("PATCH").map((s) => s.bytes)).toEqual([8 * MiB, 3 * MiB]);
    for (const s of [...tus.of("POST"), ...tus.of("PATCH")]) {
      expect(s.headers["orvano-csrf"]).toBe(signedIn.csrf_token);
      expect(s.headers["orvano-project"]).toBe(
        "prj_01jf8k2m4q0000000000000000",
      );
    }
    // The address was forgotten once the upload finished.
    expect(
      await page.evaluate(() =>
        sessionStorage.getItem("orvano.console.uploads"),
      ),
    ).toBeNull();
  });

  test("a file over the bucket's limit fails at once and sends nothing", async ({
    page,
    api,
  }) => {
    answerBucket(api, bucket("photos", { max_file_size: 1024 }));
    const tus = new TusMock();
    await tus.install(page);
    await page.goto(filesPath());
    await hydrated(page);
    await page
      .locator('input[type="file"]')
      .setInputFiles([bytes("big.bin", 2048)]);
    await expect(row(page, "big.bin")).toContainText("Failed");
    await expect(row(page, "big.bin")).toContainText(
      "This file is 2 KiB, over the bucket's limit of 1 KiB.",
    );
    await expect(
      row(page, "big.bin").getByRole("button", { name: /Retry/ }),
    ).toHaveCount(0);
    expect(tus.seen).toHaveLength(0);
  });

  test("at most three upload at once, the rest wait in order", async ({
    page,
    api,
  }) => {
    answerBucket(api);
    const tus = new TusMock();
    let running = 0;
    let most = 0;
    tus.hook = async (route, request) => {
      if (request.method() !== "POST") {
        return false;
      }
      running += 1;
      most = Math.max(most, running);
      await new Promise((r) => setTimeout(r, 150));
      running -= 1;
      await route.fallback();
      return true;
    };
    await page.route("**/v1/storage/buckets/photos/files", (route) =>
      route.request().method() === "POST"
        ? route.fulfill({
            status: 201,
            contentType: "application/json",
            body: JSON.stringify(storedFile("x")),
          })
        : route.fallback(),
    );
    await tus.install(page);
    await page.goto(filesPath());
    await hydrated(page);
    await page
      .locator('input[type="file"]')
      .setInputFiles(
        Array.from({ length: 7 }, (_, i) => bytes(`f${i}.txt`, 3)),
      );
    await expect(tray(page)).toContainText("7 done", { timeout: 10_000 });
    expect(most).toBe(3);
  });

  test("a dropped folder keeps its paths, read until an empty batch", async ({
    page,
    api,
  }) => {
    answerBucket(api, bucket(), [fileEntry(storedFile("top.txt"))]);
    const tus = new TusMock();
    await tus.install(page);
    await page.goto(filesPath());
    await hydrated(page);
    await dropTree(page.getByRole("region", { name: "Files" }), {
      "top.txt": 1,
      album: {
        "1.png": 1,
        "2.png": 1,
        "3.png": 1,
        deep: { ".hidden": 0, "4.png": 1 },
      },
    });
    for (const name of [
      "top.txt",
      "album/1.png",
      "album/2.png",
      "album/3.png",
      "album/deep/.hidden",
      "album/deep/4.png",
    ]) {
      await expect(row(page, name)).toContainText("Done");
    }
    // top.txt was already in the folder: said once for the drop.
    await expect(tray(page)).toContainText(
      "Some names you dropped are already in photos/.",
    );
  });

  test("a drop of more than 1,000 files queues nothing", async ({
    page,
    api,
  }) => {
    answerBucket(api, bucket(), [fileEntry(storedFile("x.txt"))]);
    await page.goto(filesPath());
    await hydrated(page);
    const many: Record<string, number> = {};
    for (let i = 0; i < 1001; i++) {
      many[`f${i}`] = 1;
    }
    await dropTree(
      page.getByRole("region", { name: "Files" }),
      { lots: many },
      100,
    );
    await expect(
      page.getByText("That drop holds more than 1,000 files."),
    ).toBeVisible();
    await expect(tray(page)).toHaveCount(0);
  });

  test("a viewer gets no Upload button, and a drop names the role it needs", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    answerBucket(api, bucket(), [fileEntry(storedFile("x.txt"))]);
    const tus = new TusMock();
    await tus.install(page);
    await page.goto(filesPath());
    await hydrated(page);
    await expect(page.getByRole("button", { name: "Upload" })).toHaveCount(0);
    await dropTree(page.getByRole("region", { name: "Files" }), { "a.txt": 1 });
    await expect(
      page.getByText("Uploading needs the developer role."),
    ).toBeVisible();
    expect(tus.seen).toHaveLength(0);
  });

  test("a refused upload shows the server's detail and Retry sends it again", async ({
    page,
    api,
  }) => {
    answerBucket(api);
    const tus = new TusMock();
    let first = true;
    tus.hook = async (route, request) => {
      if (request.method() === "POST" && first) {
        first = false;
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
    await page.locator('input[type="file"]').setInputFiles([bytes("a.txt", 3)]);
    await expect(row(page, "a.txt")).toContainText(
      "This bucket takes images only.",
    );
    await row(page, "a.txt")
      .getByRole("button", { name: "Retry a.txt" })
      .click();
    await expect(row(page, "a.txt")).toContainText("Done");
  });
});

test.describe("the live region (spec 0052, AC-22)", () => {
  test("a drop of more than 10 files announces a summary, never each file", async ({
    page,
    api,
  }) => {
    answerBucket(api);
    const tus = new TusMock();
    tus.hook = async (route, request) => {
      const body = request.postDataBuffer()?.toString("latin1") ?? "";
      if (body.includes('name="name"\r\n\r\nf07.bin')) {
        await route.fulfill({
          status: 503,
          contentType: "application/problem+json",
          body: JSON.stringify({
            status: 503,
            code: "storage.unavailable",
            title: "",
            detail: "The file store is not answering.",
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
    // Every text the tray's live region ever holds.
    await page.evaluate(() => {
      const said: string[] = [];
      (window as unknown as { said: string[] }).said = said;
      new MutationObserver(() => {
        for (const region of document.querySelectorAll("[role=status]")) {
          const text = region.textContent ?? "";
          if (text.includes(" uploaded") || text.includes(" failed")) {
            said.push(text);
          }
        }
      }).observe(document.body, {
        subtree: true,
        childList: true,
        characterData: true,
      });
    });
    await page
      .locator('input[type="file"]')
      .setInputFiles(
        Array.from({ length: 12 }, (_, i) =>
          bytes(`f${String(i).padStart(2, "0")}.bin`, 3),
        ),
      );
    await expect(
      page
        .getByRole("status")
        .filter({ hasText: "11 of 12 uploaded, 1 failed." }),
    ).toBeAttached({ timeout: 15_000 });
    const said = await page.evaluate(
      () => (window as unknown as { said: string[] }).said,
    );
    expect(said.some((t) => /f\d\d\.bin (uploaded|failed)/.test(t))).toBe(
      false,
    );
  });
});

test.describe("cancel, pause and resume (spec 0052, AC-16, AC-17)", () => {
  test("Cancel aborts a tus upload, deletes it on the server and forgets it", async ({
    page,
    api,
  }) => {
    answerBucket(api);
    const tus = new TusMock();
    tus.appendDelay = 2000;
    await tus.install(page);
    await page.goto(filesPath());
    await hydrated(page);
    await page
      .locator('input[type="file"]')
      .setInputFiles([bytes("big.bin", 11 * MiB)]);
    await expect.poll(() => tus.of("PATCH").length).toBe(1);
    await row(page, "big.bin")
      .getByRole("button", { name: "Cancel big.bin" })
      .click();
    await expect(row(page, "big.bin")).toContainText("Cancelled");
    await expect.poll(() => tus.of("DELETE").length).toBe(1);
    expect(tus.of("DELETE")[0].headers["orvano-csrf"]).toBe(
      signedIn.csrf_token,
    );
    expect(
      await page.evaluate(() =>
        sessionStorage.getItem("orvano.console.uploads"),
      ),
    ).toBeNull();
  });

  test("Pause keeps the address; Resume waits out a busy lease and continues from the server's offset", async ({
    page,
    api,
  }) => {
    answerBucket(api);
    const tus = new TusMock();
    tus.appendDelay = 1500;
    let busy = 2;
    tus.hook = async (route, request) => {
      if (request.method() === "HEAD" && busy > 0) {
        busy -= 1;
        await route.fulfill({
          status: 423,
          headers: { "Tus-Resumable": "1.0.0" },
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
      .setInputFiles([bytes("big.bin", 11 * MiB)]);
    await expect.poll(() => tus.of("PATCH").length).toBe(1);
    await row(page, "big.bin")
      .getByRole("button", { name: "Pause big.bin" })
      .click();
    await expect(row(page, "big.bin")).toContainText("Paused");
    expect(
      await page.evaluate(() =>
        sessionStorage.getItem("orvano.console.uploads"),
      ),
    ).toContain("upl_mock1");
    tus.appendDelay = 0;
    // The aborted chunk still lands on the server, as a real one would once its bytes arrived.
    await expect.poll(() => tus.uploads.get("upl_mock1")!.offset).toBe(8 * MiB);
    await row(page, "big.bin")
      .getByRole("button", { name: "Resume big.bin" })
      .click();
    await expect(row(page, "big.bin")).toContainText("Done", {
      timeout: 15_000,
    });
    expect(tus.of("HEAD").length).toBeGreaterThanOrEqual(3);
    expect(tus.of("POST")).toHaveLength(1);
    expect(tus.of("PATCH").at(-1)!.bytes).toBe(3 * MiB);
  });

  test("after a reload the tray says what stopped, and the same file continues with Resumed at N%", async ({
    page,
    api,
  }) => {
    answerBucket(api);
    const tus = new TusMock();
    tus.appendDelay = 1500;
    const planted = tus.plant("big.bin", 11 * MiB, 8 * MiB);
    await tus.install(page);
    await page.addInitScript(
      ({ url, size }) => {
        if (sessionStorage.getItem("planted") === null) {
          sessionStorage.setItem("planted", "1");
          sessionStorage.setItem(
            "orvano.console.uploads",
            JSON.stringify([
              {
                project: "prj_01jf8k2m4q0000000000000000",
                bucket: "photos",
                name: "big.bin",
                size,
                last_modified: 1_700_000_000_000,
                url,
                saved_at: Date.now(),
              },
              {
                project: "prj_01jf8k2m4q0000000000000000",
                bucket: "photos",
                name: "old.bin",
                size: 1,
                last_modified: 1,
                url: "/v1/storage/buckets/photos/uploads/upl_old",
                saved_at: Date.now() - 31 * 24 * 60 * 60 * 1000,
              },
            ]),
          );
        }
      },
      { url: tus.pathOf(planted), size: 11 * MiB },
    );
    await page.goto(filesPath());
    await hydrated(page);
    await expect(tray(page)).toContainText(
      "1 upload stopped when the page closed. Drop the same files on the same folder to continue.",
    );
    // Playwright's file payload has no last modified time, so the page builds the file itself.
    await page
      .locator('input[type="file"]')
      .evaluate((input: HTMLInputElement, size) => {
        const transfer = new DataTransfer();
        transfer.items.add(
          new File([new Uint8Array(size)], "big.bin", {
            lastModified: 1_700_000_000_000,
          }),
        );
        input.files = transfer.files;
        input.dispatchEvent(new Event("change", { bubbles: true }));
      }, 11 * MiB);
    await expect(row(page, "big.bin")).toContainText("Resumed at 72%");
    await expect(row(page, "big.bin")).toContainText("Done", {
      timeout: 15_000,
    });
    expect(tus.of("POST")).toHaveLength(0);
    expect(tus.of("PATCH").map((s) => s.bytes)).toEqual([3 * MiB]);
  });

  test("Clear finished empties Done and Cancelled, and the tray collapses to one line", async ({
    page,
    api,
  }) => {
    answerBucket(api);
    const tus = new TusMock();
    await tus.install(page);
    await page.goto(filesPath());
    await hydrated(page);
    await page.locator('input[type="file"]').setInputFiles([bytes("a.txt", 1)]);
    await expect(row(page, "a.txt")).toContainText("Done");
    await tray(page).getByRole("button", { name: "Collapse uploads" }).click();
    await expect(tray(page).getByRole("list")).toBeHidden();
    await expect(tray(page)).toContainText("1 done");
    await tray(page).getByRole("button", { name: "Expand uploads" }).click();
    await tray(page).getByRole("button", { name: "Clear finished" }).click();
    await expect(tray(page)).toHaveCount(0);
  });

  test("uploads keep going while you move to another project page", async ({
    page,
    api,
  }) => {
    answerBucket(api);
    const tus = new TusMock();
    tus.appendDelay = 800;
    await tus.install(page);
    await page.goto(filesPath());
    await hydrated(page);
    await page
      .locator('input[type="file"]')
      .setInputFiles([bytes("big.bin", 11 * MiB)]);
    await expect.poll(() => tus.of("PATCH").length).toBe(1);
    await page
      .getByRole("navigation", { name: "Project" })
      .getByRole("link", { name: "Realtime" })
      .click();
    await expect(page).toHaveURL(/realtime/);
    await expect(row(page, "big.bin")).toContainText("Done", {
      timeout: 15_000,
    });
  });

  test("a bucket deleted under an upload fails it with the server's 404", async ({
    page,
    api,
  }) => {
    answerBucket(api);
    const tus = new TusMock();
    tus.hook = async (route, request) => {
      if (request.method() === "POST") {
        await route.fulfill({
          status: 404,
          contentType: "application/problem+json",
          body: JSON.stringify({
            status: 404,
            code: "storage.bucket_not_found",
            title: "",
            detail: "No bucket named photos.",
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
    await page.locator('input[type="file"]').setInputFiles([bytes("a.txt", 1)]);
    await expect(row(page, "a.txt")).toContainText("No bucket named photos.");
  });
});

/** Picks a file of `size` bytes with a fixed last modified time, so a second pick is the same file to resume (AC-17). */
async function pickSameFile(
  page: import("@playwright/test").Page,
  name: string,
  size: number,
) {
  await page.locator('input[type="file"]').evaluate(
    (input: HTMLInputElement, { name, size }) => {
      const transfer = new DataTransfer();
      transfer.items.add(
        new File([new Uint8Array(size)], name, {
          lastModified: 1_700_000_000_000,
        }),
      );
      input.files = transfer.files;
      input.dispatchEvent(new Event("change", { bubbles: true }));
    },
    { name, size },
  );
}

test.describe("upload failures (spec 0052, AC-15, AC-17)", () => {
  test("a 401 in the middle of a tus upload opens sign in once, empties the queue and keeps the address to resume", async ({
    page,
    api,
  }) => {
    // covers: AC-15, AC-17
    answerBucket(api);
    const tus = new TusMock();
    tus.hook = async (route, request) => {
      if (request.method() === "PATCH" && tus.of("PATCH").length === 2) {
        await route.fulfill({
          status: 401,
          contentType: "application/problem+json",
          body: JSON.stringify({
            status: 401,
            code: "auth.session_ended",
            title: "",
            detail: "The session ended.",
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
    const before = api.sent("GET /v1/account/session").length;
    api.set("GET /v1/account/session", unauthorized);
    await pickSameFile(page, "big.bin", 20 * MiB);

    await expect(page).toHaveURL(/\/console\/sign-in\//);
    await expect(page.getByRole("region", { name: "Uploads" })).toHaveCount(0);
    // One read of the session learns it ended: no loop toward the rate limit.
    expect(
      api.sent("GET /v1/account/session").length - before,
    ).toBeLessThanOrEqual(2);
    expect(
      await page.evaluate(() =>
        sessionStorage.getItem("orvano.console.uploads"),
      ),
    ).toContain("upl_mock1");
    expect(tus.of("DELETE")).toHaveLength(0);

    // Signed in again, the same file on the same folder continues where the server stopped.
    api.set("GET /v1/account/session", { status: 200, body: signedIn });
    tus.appendDelay = 1500;
    await page.goto(filesPath());
    await hydrated(page);
    await pickSameFile(page, "big.bin", 20 * MiB);
    await expect(row(page, "big.bin")).toContainText("Resumed at 40%");
    await expect(row(page, "big.bin")).toContainText("Done", {
      timeout: 15_000,
    });
    expect(tus.of("POST")).toHaveLength(1);
  });

  test("a 403 during an upload fails it with the server's detail and reads the session again", async ({
    page,
    api,
  }) => {
    // covers: AC-15, AC-21
    answerBucket(api);
    const tus = new TusMock();
    tus.hook = async (route, request) => {
      if (request.method() === "POST") {
        await route.fulfill({
          status: 403,
          contentType: "application/problem+json",
          body: JSON.stringify({
            status: 403,
            code: "auth.role_required",
            title: "",
            detail: "This needs the developer role.",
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
    const before = api.sent("GET /v1/account/session").length;
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    await page.locator('input[type="file"]').setInputFiles([bytes("a.txt", 3)]);

    await expect(row(page, "a.txt")).toContainText(
      "This needs the developer role.",
    );
    await expect
      .poll(() => api.sent("GET /v1/account/session").length)
      .toBeGreaterThan(before);
    await expect(
      page.getByRole("button", { name: "Upload", exact: true }),
    ).toHaveCount(0);
    await expect(
      row(page, "a.txt").getByRole("button", { name: "Retry a.txt" }),
    ).toBeVisible();
  });

  test("a connection dropped in a chunk keeps what arrived, and the upload continues from the server's offset", async ({
    page,
    api,
  }) => {
    // covers: AC-15, AC-16
    answerBucket(api);
    const tus = new TusMock();
    let dropped = false;
    tus.hook = async (route, request, upload) => {
      if (request.method() === "PATCH" && !dropped && upload) {
        dropped = true;
        // Half the chunk reached the server before the connection went.
        upload.offset = 4 * MiB;
        await route.abort("connectionreset");
        return true;
      }
      return false;
    };
    await tus.install(page);
    await page.goto(filesPath());
    await hydrated(page);
    await page
      .locator('input[type="file"]')
      .setInputFiles([bytes("big.bin", 11 * MiB)]);

    const retry = row(page, "big.bin").getByRole("button", {
      name: "Retry big.bin",
    });
    // The SDK may resume by itself; if it gives up, the tray offers Retry.
    await expect(
      row(page, "big.bin")
        .getByText(/Done|Failed/)
        .first(),
    ).toBeVisible({ timeout: 15_000 });
    if (await retry.isVisible()) {
      await retry.click();
    }
    await expect(row(page, "big.bin")).toContainText("Done", {
      timeout: 15_000,
    });
    expect(tus.of("POST")).toHaveLength(1);
    const appends = tus.of("PATCH");
    expect(appends.at(-1)!.headers["upload-offset"]).toBe(String(4 * MiB));
    expect(appends.at(-1)!.bytes).toBe(7 * MiB);
    expect(tus.uploads.get("upl_mock1")!.offset).toBe(11 * MiB);
  });
});

export { apiPage, problem };
