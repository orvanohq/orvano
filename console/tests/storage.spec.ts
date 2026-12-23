import { expect, page as apiPage, problem, test } from "./fixtures";
import { hydrated } from "./helpers";
import {
  answerBucket,
  browseKey,
  bucket,
  fileEntry,
  filesPath,
  folder,
  storagePath,
  storedFile,
} from "./storage";

/** The browse requests sent, as their query parameters. */
function browses(
  api: { requests: { method: string; path: string; search: string }[] },
  name = "photos",
) {
  return api.requests
    .filter((r) => `${r.method} ${r.path}` === browseKey(name))
    .map((r) => new URLSearchParams(r.search));
}

test.describe("the bucket list (spec 0052, AC-7)", () => {
  test("no buckets: the empty state offers New bucket", async ({ page }) => {
    await page.goto(storagePath());
    await expect(page).toHaveTitle("Storage · Orvano");
    await expect(page.getByRole("heading", { level: 1 })).toHaveText("Storage");
    await expect(
      page.getByRole("heading", { name: "No buckets yet" }),
    ).toBeVisible();
    await expect(
      page.getByRole("navigation", { name: "Buckets" }),
    ).toContainText("No buckets yet.");
    await expect(
      page.getByRole("main").getByRole("button", { name: "New bucket" }),
    ).toHaveCount(1);
    // The panel's own button sits in its column, outside main (spec 0074, AC-21).
    await expect(
      page
        .getByRole("navigation", { name: "Buckets" })
        .getByRole("button", { name: "New bucket" }),
    ).toHaveCount(1);
  });

  test("buckets show their access, limit, types and update, and link to the bucket", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/storage/buckets", {
      status: 200,
      body: apiPage([
        bucket("avatars", { public: true, allowed_mime_types: ["image/*"] }),
        bucket("photos"),
      ]),
    });
    await page.goto(storagePath());
    const table = page
      .getByRole("group", { name: "Buckets" })
      .getByRole("table");
    const avatars = table.getByRole("row", { name: /avatars/ });
    await expect(avatars).toContainText("Public");
    await expect(avatars).toContainText("50 MiB");
    await expect(avatars).toContainText("image/*");
    await expect(table.getByRole("row", { name: /photos/ })).toContainText(
      "Private",
    );
    await expect(table.getByRole("row", { name: /photos/ })).toContainText(
      "Any type",
    );
    await expect(
      page
        .getByRole("navigation", { name: "Buckets" })
        .getByRole("link", { name: "avatars Public" }),
    ).toBeVisible();
  });

  test("a failed list shows the problem and Retry", async ({ page, api }) => {
    api.set(
      "GET /v1/storage/buckets",
      problem(500, "internal.error", "Something broke."),
      { status: 200, body: apiPage([bucket()]) },
    );
    await page.goto(storagePath());
    await expect(
      page
        .getByRole("main")
        .getByRole("alert")
        .filter({ hasText: "Something broke." }),
    ).toBeVisible();
    await page
      .getByRole("main")
      .getByRole("button", { name: "Try again" })
      .click();
    await expect(page.getByRole("group", { name: "Buckets" })).toContainText(
      "photos",
    );
  });

  test("Load more past 50", async ({ page, api }) => {
    api.set("GET /v1/storage/buckets", {
      status: 200,
      body: apiPage([bucket("a1")], "next"),
    });
    api.set("GET /v1/storage/buckets?limit=50&cursor=next", {
      status: 200,
      body: apiPage([bucket("b2")]),
    });
    api.set("GET /v1/storage/buckets?cursor=next&limit=50", {
      status: 200,
      body: apiPage([bucket("b2")]),
    });
    await page.goto(storagePath());
    await page
      .getByRole("navigation", { name: "Buckets" })
      .getByRole("button", { name: "Load more" })
      .click();
    await expect(page.getByRole("group", { name: "Buckets" })).toContainText(
      "b2",
    );
  });
});

test.describe("browsing a bucket (spec 0052, AC-9, AC-10)", () => {
  const cat = storedFile("cat.png");
  const notes = storedFile("notes.txt", { mime_type: "text/plain", size: 5 });

  test("folders and files in the server's order, the tabs and the breadcrumb", async ({
    page,
    api,
  }) => {
    answerBucket(api, bucket(), [
      folder("a/"),
      fileEntry(cat),
      fileEntry(notes),
    ]);
    await page.goto(filesPath());
    await expect(page).toHaveTitle("Storage · Orvano");
    await expect(page.getByRole("heading", { level: 1 })).toHaveText("photos");
    const tabs = page.getByRole("navigation", { name: "Bucket pages" });
    await expect(tabs.getByRole("link", { name: "Files" })).toHaveAttribute(
      "aria-current",
      "page",
    );
    await expect(tabs.getByRole("link", { name: "Rules" })).toBeVisible();
    await expect(tabs.getByRole("link", { name: "Settings" })).toBeVisible();
    await expect(
      page
        .getByRole("navigation", { name: "Buckets" })
        .getByRole("link", { name: "photos" }),
    ).toHaveAttribute("aria-current", "page");

    const rows = page.getByRole("group", { name: "Files" }).getByRole("row");
    await expect(rows).toHaveCount(4);
    await expect(rows.nth(1)).toContainText("a/");
    await expect(rows.nth(1)).toContainText("Folder");
    await expect(rows.nth(2)).toContainText("cat.png");
    await expect(rows.nth(2)).toContainText("2 KiB");
    await expect(rows.nth(3)).toContainText("5 bytes");

    const sent = browses(api);
    expect(sent[0].get("limit")).toBe("100");
    expect(sent[0].get("thumbnail")).toBe("320");
    expect(sent[0].has("prefix")).toBe(false);
  });

  test("a folder opens by its path and the breadcrumb leads back", async ({
    page,
    api,
  }) => {
    answerBucket(api, bucket(), [folder("a/")]);
    api.set(`${browseKey()}?prefix=a%2F&thumbnail=320&limit=100`, {
      status: 200,
      body: apiPage([
        folder("a/b/", "a/"),
        fileEntry(storedFile("a/x.png"), "a/"),
      ]),
    });
    await page.goto(filesPath());
    await hydrated(page);
    await page.getByRole("link", { name: "a/" }).click();
    await expect(page).toHaveURL(/prefix=a%2F/);
    await expect(page.getByRole("group", { name: "Files" })).toContainText(
      "x.png",
    );
    expect(browses(api).some((p) => p.get("prefix") === "a/")).toBe(true);
    const crumbs = page.getByRole("navigation", { name: "Folder" });
    await expect(crumbs.getByRole("link", { name: "a" })).toHaveAttribute(
      "aria-current",
      "page",
    );
    await crumbs.getByRole("link", { name: "photos" }).click();
    await expect(page).not.toHaveURL(/prefix=/);
  });

  test("Load more fetches the next page with the cursor", async ({
    page,
    api,
  }) => {
    answerBucket(api);
    api.set(browseKey(), {
      status: 200,
      body: apiPage([fileEntry(storedFile("one.png"))], "c1"),
    });
    api.set(`${browseKey()}?thumbnail=320&limit=100&cursor=c1`, {
      status: 200,
      body: apiPage([fileEntry(storedFile("two.png"))]),
    });
    await page.goto(filesPath());
    await page.getByRole("button", { name: "Load more" }).click();
    await expect(page.getByRole("group", { name: "Files" })).toContainText(
      "two.png",
    );
    await expect(page.getByRole("button", { name: "Load more" })).toHaveCount(
      0,
    );
    expect(browses(api).some((p) => p.get("cursor") === "c1")).toBe(true);
  });

  test("a folder of 1,000 files pages in by 100, keeps the selection across Load more, and selects all of them", async ({
    page,
    api,
  }) => {
    // covers: AC-3, AC-10, AC-19 (a large list in the console)
    // The page answers each step in about half a second at 1,000 rows, but every role lookup reads them
    // all again, which took Firefox just over 30 seconds on a CI runner.
    test.slow();
    answerBucket(api);
    const names = Array.from(
      { length: 1000 },
      (_, i) => `f${String(i).padStart(4, "0")}.txt`,
    );
    const pageOf = (n: number) =>
      apiPage(
        names
          .slice(n * 100, n * 100 + 100)
          .map((name) =>
            fileEntry(storedFile(name, { mime_type: "text/plain" })),
          ),
        n < 9 ? `c${n + 1}` : null,
      );
    api.set(browseKey(), { status: 200, body: pageOf(0) });
    for (let n = 1; n < 10; n++) {
      api.set(`${browseKey()}?thumbnail=320&limit=100&cursor=c${n}`, {
        status: 200,
        body: pageOf(n),
      });
    }
    await page.goto(filesPath());
    await hydrated(page);
    const rows = page
      .getByRole("group", { name: "Files" })
      .getByRole("row")
      .filter({ has: page.getByRole("link") });
    await expect(rows).toHaveCount(100);

    // A selection made on the first page stays while more load.
    await page
      .getByRole("checkbox", { name: "Select every loaded file" })
      .check();
    await expect(page.getByText("100 files selected")).toBeVisible();
    for (let n = 1; n < 10; n++) {
      await page.getByRole("button", { name: "Load more" }).click();
      await expect(rows).toHaveCount((n + 1) * 100);
    }
    await expect(page.getByRole("button", { name: "Load more" })).toHaveCount(
      0,
    );
    await expect(page.getByText("100 files selected")).toBeVisible();
    expect(new Set(browses(api).map((p) => p.get("cursor"))).size).toBe(10);

    // Selecting all takes every loaded file, and the delete question names ten and counts the rest.
    await page
      .getByRole("checkbox", { name: "Select every loaded file" })
      .check();
    await expect(page.getByText("1000 files selected")).toBeVisible();
    await page.getByRole("button", { name: "Delete selected" }).click();
    const ask = page.getByRole("dialog", { name: "Delete 1000 files?" });
    await expect(ask.getByRole("listitem")).toHaveCount(11);
    await expect(ask.getByRole("listitem").last()).toHaveText("and 990 more");
    await ask.getByRole("button", { name: "Cancel" }).click();
    await expect(page.getByText("1000 files selected")).toBeVisible();
  });

  test("the empty bucket, the empty folder and no match have their own words", async ({
    page,
    api,
  }) => {
    answerBucket(api);
    await page.goto(filesPath());
    await expect(
      page.getByRole("heading", { name: "This bucket is empty" }),
    ).toBeVisible();
    await page.goto(filesPath("photos", "new/"));
    await expect(
      page.getByText("This folder is empty. Files you upload here create it."),
    ).toBeVisible();
    await page.goto(filesPath("photos", "", "&filter=zz"));
    await expect(
      page.getByRole("heading", { name: "No matches" }),
    ).toBeVisible();
    expect(browses(api).some((p) => p.get("prefix") === "zz")).toBe(true);
  });

  test("the filter browses folder plus text after typing stops, and keeps it in the address", async ({
    page,
    api,
  }) => {
    answerBucket(api, bucket(), [fileEntry(cat), fileEntry(notes)]);
    await page.goto(filesPath("photos", "a/"));
    await hydrated(page);
    await page
      .getByRole("searchbox", { name: "Filter by name start" })
      .fill("ca");
    await expect(page).toHaveURL(/filter=ca/);
    await expect
      .poll(() => browses(api).some((p) => p.get("prefix") === "a/ca"))
      .toBe(true);
    // Typing never sent a browse per key.
    expect(browses(api).filter((p) => p.get("prefix") === "a/c")).toHaveLength(
      0,
    );
  });

  test("a browse error shows the problem and Retry", async ({ page, api }) => {
    answerBucket(api);
    api.set(
      browseKey(),
      problem(503, "internal.unavailable", "Orvano is busy."),
      {
        status: 200,
        body: apiPage([fileEntry(cat)]),
      },
    );
    await page.goto(filesPath());
    await expect(
      page.getByRole("alert").filter({ hasText: "Orvano is busy." }),
    ).toBeVisible();
    await page.getByRole("button", { name: "Try again" }).click();
    await expect(page.getByRole("group", { name: "Files" })).toContainText(
      "cat.png",
    );
  });

  test("a bucket the project does not have says so", async ({ page, api }) => {
    api.set(
      "GET /v1/storage/buckets/nope",
      problem(404, "storage.bucket_not_found", "No bucket named nope."),
    );
    await page.goto(filesPath("nope"));
    await expect(
      page.getByRole("heading", { name: "Bucket not found" }),
    ).toBeVisible();
    await expect(
      page.getByRole("link", { name: "See all buckets" }),
    ).toBeVisible();
  });

  test("a prefix that is not a folder is dropped with a notice", async ({
    page,
    api,
  }) => {
    answerBucket(api, bucket(), [fileEntry(cat)]);
    for (const bad of ["a", "a//", "../", "a/./"]) {
      await page.goto(filesPath("photos", bad));
      await expect(
        page.getByRole("status").filter({ hasText: "was not a valid folder" }),
      ).toBeVisible();
      await expect(page).not.toHaveURL(/prefix=/);
    }
  });

  test("the grid view is kept per browser", async ({ page, api }) => {
    answerBucket(api, bucket(), [folder("a/"), fileEntry(cat)]);
    await page.goto(filesPath());
    await hydrated(page);
    await page.getByRole("button", { name: "Grid" }).click();
    const grid = page.getByRole("list", {
      name: "Folders and files in photos/",
    });
    await expect(grid.getByRole("listitem")).toHaveCount(2);
    await page.reload();
    await expect(page.getByRole("button", { name: "Grid" })).toHaveAttribute(
      "aria-pressed",
      "true",
    );
    expect(
      await page.evaluate(() =>
        localStorage.getItem("orvano.console.storage.view"),
      ),
    ).toBe("grid");
  });
});

test.describe("new bucket (spec 0052, AC-8)", () => {
  test("creates the bucket with the size in bytes and opens it", async ({
    page,
    api,
  }) => {
    const created = bucket("avatars", {
      max_file_size: 2 * 1024 ** 3,
      allowed_mime_types: ["image/*"],
    });
    api.set("POST /v1/storage/buckets", { status: 201, body: created });
    api.set("GET /v1/storage/buckets/avatars", { status: 200, body: created });
    api.set(browseKey("avatars"), { status: 200, body: apiPage([]) });
    await page.goto(storagePath());
    await hydrated(page);
    await page
      .getByRole("navigation", { name: "Buckets" })
      .getByRole("button", { name: "New bucket" })
      .click();
    const dialog = page.getByRole("dialog", { name: "New bucket" });
    await expect(dialog).toContainText(
      "App users and guests get no access until you add rules.",
    );
    await dialog.getByLabel("Name").fill("avatars");
    await dialog.getByLabel("Max file size").fill("2");
    await dialog.getByRole("combobox", { name: "Size unit" }).click();
    await page.getByRole("option", { name: "GiB" }).click();
    await dialog.getByLabel("Allowed types").fill("image/*");
    await dialog.getByRole("button", { name: "Create bucket" }).click();
    await expect(page).toHaveURL(/bucket=avatars/);
    const body = api.sent("POST /v1/storage/buckets")[0].body;
    expect(body).toEqual({
      name: "avatars",
      max_file_size: 2147483648,
      allowed_mime_types: ["image/*"],
      public: false,
    });
  });

  test("checks the name and types first, and shows a taken name under the field", async ({
    page,
    api,
  }) => {
    api.set(
      "POST /v1/storage/buckets",
      problem(409, "storage.bucket_exists", "A bucket named photos exists."),
    );
    await page.goto(storagePath());
    await hydrated(page);
    await page
      .getByRole("navigation", { name: "Buckets" })
      .getByRole("button", { name: "New bucket" })
      .click();
    const dialog = page.getByRole("dialog", { name: "New bucket" });
    await dialog.getByLabel("Name").fill("Bad Name");
    await dialog.getByLabel("Allowed types").fill("png");
    await dialog.getByRole("button", { name: "Create bucket" }).click();
    await expect(dialog).toContainText("Use 1 to 63 lowercase letters");
    await expect(dialog).toContainText("png is not a type");
    expect(api.sent("POST /v1/storage/buckets")).toHaveLength(0);
    await dialog.getByLabel("Name").fill("photos");
    await dialog.getByLabel("Allowed types").fill("");
    await dialog.getByRole("button", { name: "Create bucket" }).click();
    await expect(dialog).toContainText(
      "This project already has a bucket with this name.",
    );
  });

  test("a limit reached shows in the dialog's alert", async ({ page, api }) => {
    api.set(
      "POST /v1/storage/buckets",
      problem(
        409,
        "storage.bucket_limit_reached",
        "This project has 100 buckets.",
      ),
    );
    await page.goto(storagePath());
    await hydrated(page);
    await page
      .getByRole("navigation", { name: "Buckets" })
      .getByRole("button", { name: "New bucket" })
      .click();
    const dialog = page.getByRole("dialog", { name: "New bucket" });
    await dialog.getByLabel("Name").fill("more");
    await dialog.getByRole("button", { name: "Create bucket" }).click();
    await expect(dialog.getByRole("alert")).toContainText(
      "This project has 100 buckets.",
    );
  });
});
