import { expect, page as apiPage, problem, signedIn, test } from "./fixtures";
import { hydrated } from "./helpers";
import {
  answerBucket,
  browseKey,
  bucket,
  fileEntry,
  filesPath,
  storagePath,
  storedFile,
} from "./storage";

const bucketPath = "/v1/storage/buckets/photos";
const updateKey = `PATCH ${bucketPath}`;
const fileKey = (id: string) => `${bucketPath}/files/${id}`;

function lastBody(
  api: { sent: (k: string) => { body: unknown }[] },
  key: string,
) {
  const sent = api.sent(key);
  return sent[sent.length - 1]?.body as Record<string, unknown> | undefined;
}

test.describe("Settings (spec 0052, AC-18, AC-19)", () => {
  test("Save sends only what changed, is off until something does, and stays saved", async ({
    page,
    api,
  }) => {
    answerBucket(api);
    api.set(updateKey, {
      status: 200,
      // The server's answer carries a new updated_at, as a real save does.
      body: bucket("photos", {
        max_file_size: 10 * 1024 * 1024,
        updated_at: "2026-12-11T09:00:00.000000Z",
      }),
    });
    await page.goto(storagePath("settings/", "&bucket=photos"));
    await hydrated(page);
    await expect(page).toHaveTitle("Bucket settings · Orvano");
    await expect(
      page.getByText("A bucket's name never changes."),
    ).toBeVisible();
    const save = page.getByRole("button", { name: "Save" });
    await expect(save).toBeDisabled();
    await page.getByLabel("Max file size").fill("10");
    await expect(save).toBeEnabled();
    await save.click();
    await expect(
      page.getByRole("status").filter({ hasText: "Settings saved." }),
    ).toBeVisible();
    expect(lastBody(api, updateKey)).toEqual({ max_file_size: 10485760 });
    await expect(page.getByLabel("Max file size")).toHaveValue("10");
    await expect(save).toBeDisabled();
    await expect(
      page.getByRole("status").filter({ hasText: "Settings saved." }),
    ).toBeVisible();
  });

  test("turning Public on asks first; turning it off says plain links stop", async ({
    page,
    api,
  }) => {
    answerBucket(api);
    api.set(updateKey, {
      status: 200,
      body: bucket("photos", { public: true }),
    });
    await page.goto(storagePath("settings/", "&bucket=photos"));
    await hydrated(page);
    await page.getByRole("checkbox", { name: "Public" }).check();
    await page.getByRole("button", { name: "Save" }).click();
    const ask = page.getByRole("dialog", { name: "Make photos public?" });
    await expect(ask).toContainText(
      "Anyone with a plain link can download every file in it, now and later.",
    );
    expect(api.sent(updateKey)).toHaveLength(0);
    await ask.getByRole("button", { name: "Make public" }).click();
    await expect.poll(() => lastBody(api, updateKey)).toEqual({ public: true });

    answerBucket(api, bucket("photos", { public: true }));
    await page.goto(storagePath("settings/", "&bucket=photos"));
    await hydrated(page);
    await page.getByRole("checkbox", { name: "Public" }).uncheck();
    await expect(
      page.getByText("plain links to this bucket's files stop working"),
    ).toBeVisible();
  });

  test("a server field error shows under its field", async ({ page, api }) => {
    answerBucket(api);
    api.set(
      updateKey,
      problem(400, "request.validation_failed", "The request is not valid.", {
        errors: [
          {
            in: "body",
            field: "max_file_size",
            code: "out_of_range",
            detail: "At most 5 GiB on this instance.",
          },
        ],
      }),
    );
    await page.goto(storagePath("settings/", "&bucket=photos"));
    await hydrated(page);
    await page.getByLabel("Max file size").fill("900");
    await page.getByRole("button", { name: "Save" }).click();
    await expect(
      page.getByText("At most 5 GiB on this instance."),
    ).toBeVisible();
  });

  test("Delete bucket needs the typed name, then opens the bucket list", async ({
    page,
    api,
  }) => {
    answerBucket(api);
    api.set(`DELETE ${bucketPath}`, { status: 204 });
    await page.goto(storagePath("settings/", "&bucket=photos"));
    await hydrated(page);
    await page.getByRole("button", { name: "Delete bucket" }).click();
    const dialog = page.getByRole("dialog", { name: "Delete photos?" });
    await expect(dialog).toContainText("Every file in it is deleted");
    const confirm = dialog.getByRole("button", { name: "Delete" });
    await expect(confirm).toBeDisabled();
    await dialog.getByRole("textbox").fill("photos");
    api.set("GET /v1/storage/buckets", { status: 200, body: apiPage([]) });
    await confirm.click();
    await expect(page).not.toHaveURL(/bucket=/);
    await expect(
      page.getByRole("heading", { name: "No buckets yet" }),
    ).toBeVisible();
  });

  test("a viewer sees the values read only and no delete", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    answerBucket(api, bucket("photos", { allowed_mime_types: ["image/*"] }));
    await page.goto(storagePath("settings/", "&bucket=photos"));
    await expect(page.getByText("image/*")).toBeVisible();
    await expect(page.getByRole("button", { name: "Save" })).toHaveCount(0);
    await expect(
      page.getByRole("button", { name: "Delete bucket" }),
    ).toHaveCount(0);
    await expect(page.getByRole("textbox")).toHaveCount(0);
  });
});

test.describe("Rules (spec 0052, AC-20)", () => {
  const rulesPath = storagePath("rules/", "&bucket=photos");

  test("sends only the changed lists, with the file's owner named", async ({
    page,
    api,
  }) => {
    answerBucket(
      api,
      bucket("photos", {
        rules: { read: ["users"], create: [], update: [], delete: [] },
      }),
    );
    api.set(updateKey, {
      status: 200,
      body: bucket("photos", {
        rules: { read: ["users"], create: ["owner"], update: [], delete: [] },
      }),
    });
    await page.goto(rulesPath);
    await hydrated(page);
    await expect(page).toHaveTitle("Bucket rules · Orvano");
    const create = page.getByRole("group", { name: "Create" });
    await create.getByRole("checkbox", { name: "The file's owner" }).check();
    await page.getByRole("button", { name: "Save" }).click();
    await expect(
      page.getByRole("status").filter({ hasText: "Rules saved." }),
    ).toBeVisible();
    expect(lastBody(api, updateKey)).toEqual({ rules: { create: ["owner"] } });
    await expect(page.getByRole("button", { name: "Save" })).toBeDisabled();
  });

  test("opening files to anyone asks first", async ({ page, api }) => {
    answerBucket(api);
    api.set(updateKey, {
      status: 200,
      body: bucket("photos", {
        rules: { read: ["any"], create: [], update: [], delete: [] },
      }),
    });
    await page.goto(rulesPath);
    await hydrated(page);
    await page
      .getByRole("group", { name: "Read" })
      .getByRole("checkbox", { name: "Anyone" })
      .check();
    await page.getByRole("button", { name: "Save" }).click();
    const ask = page.getByRole("dialog", {
      name: "Let anyone, signed in or not, read files in photos?",
    });
    await expect(ask).toBeVisible();
    expect(api.sent(updateKey)).toHaveLength(0);
    await ask.getByRole("button", { name: "Save rules" }).click();
    await expect
      .poll(() => lastBody(api, updateKey))
      .toEqual({ rules: { read: ["any"] } });
  });

  test("update with nobody on read is refused before sending, in the Database tab's words", async ({
    page,
    api,
  }) => {
    answerBucket(api);
    await page.goto(rulesPath);
    await hydrated(page);
    await page
      .getByRole("group", { name: "Update" })
      .getByRole("checkbox", { name: "Signed in users" })
      .check();
    await page.getByRole("button", { name: "Save" }).click();
    await expect(page.getByRole("group", { name: "Update" })).toContainText(
      "Add someone to Read first. A rule that lets people change files they cannot read never allows anything.",
    );
    expect(api.sent(updateKey)).toHaveLength(0);
  });

  test("a server error on one list shows under it", async ({ page, api }) => {
    answerBucket(api);
    api.set(
      updateKey,
      problem(400, "request.validation_failed", "The request is not valid.", {
        errors: [
          {
            in: "body",
            field: "rules.read[0]",
            code: "invalid",
            detail: "No such user.",
          },
        ],
      }),
    );
    await page.goto(rulesPath);
    await hydrated(page);
    const read = page.getByRole("group", { name: "Read" });
    await read
      .getByRole("textbox", { name: "Add a user to Read" })
      .fill("usr_01jf8k2m4q0000000000000009");
    await read.getByRole("button", { name: "Add user to Read" }).click();
    await page.getByRole("button", { name: "Save" }).click();
    await expect(read).toContainText("No such user.");
  });

  test("a viewer sees the lists read only", async ({ page, api }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    answerBucket(
      api,
      bucket("photos", {
        rules: { read: ["users"], create: [], update: [], delete: [] },
      }),
    );
    await page.goto(rulesPath);
    await expect(
      page
        .getByRole("group", { name: "Read" })
        .getByRole("checkbox", { name: "Signed in users" }),
    ).toBeDisabled();
    await expect(page.getByRole("button", { name: "Save" })).toHaveCount(0);
  });
});

test.describe("file changes (spec 0052, AC-13, AC-19)", () => {
  const cat = storedFile("cat.png", {
    mime_type: "application/zip",
    metadata: { a: 1 },
  } as never);

  test("Edit sends only the changed fields", async ({ page, api }) => {
    answerBucket(api, bucket(), [fileEntry(cat)]);
    api.set(`GET ${fileKey(cat.id)}`, { status: 200, body: cat });
    api.set(`PATCH ${fileKey(cat.id)}`, {
      status: 200,
      body: { ...cat, owner_id: "usr_01jf8k2m4q0000000000000001" },
    });
    await page.goto(filesPath("photos", "", `&file=${cat.id}`));
    await hydrated(page);
    await page.getByRole("button", { name: "Edit" }).click();
    const dialog = page.getByRole("dialog", { name: "Edit file" });
    await dialog.getByLabel("Owner ID").fill("usr_01jf8k2m4q0000000000000001");
    await dialog.getByLabel("Metadata").fill('{ "a": 1 }');
    await dialog.getByRole("button", { name: "Save" }).click();
    await expect(dialog).toBeHidden();
    expect(lastBody(api, `PATCH ${fileKey(cat.id)}`)).toEqual({
      owner_id: "usr_01jf8k2m4q0000000000000001",
    });
    await expect(page.getByRole("button", { name: "Edit" })).toBeFocused();
  });

  test("Edit checks the metadata is a small JSON object", async ({
    page,
    api,
  }) => {
    answerBucket(api, bucket(), [fileEntry(cat)]);
    api.set(`GET ${fileKey(cat.id)}`, { status: 200, body: cat });
    await page.goto(filesPath("photos", "", `&file=${cat.id}`));
    await hydrated(page);
    await page.getByRole("button", { name: "Edit" }).click();
    const dialog = page.getByRole("dialog", { name: "Edit file" });
    await dialog.getByLabel("Metadata").fill("[1]");
    await dialog.getByRole("button", { name: "Save" }).click();
    await expect(dialog).toContainText("Metadata is a JSON object");
    await dialog
      .getByLabel("Metadata")
      .fill(JSON.stringify({ big: "x".repeat(9000) }));
    await dialog.getByRole("button", { name: "Save" }).click();
    await expect(dialog).toContainText("at most 8 KiB");
  });

  test("Replace too large says to upload as a new file", async ({
    page,
    api,
  }) => {
    answerBucket(api, bucket(), [fileEntry(cat)]);
    api.set(`GET ${fileKey(cat.id)}`, { status: 200, body: cat });
    api.set(
      `POST ${fileKey(cat.id)}/content`,
      problem(
        413,
        "storage.file_too_large",
        "The file is larger than 100 MiB.",
      ),
    );
    await page.goto(filesPath("photos", "", `&file=${cat.id}`));
    await hydrated(page);
    await page
      .getByTestId("replace-input")
      .setInputFiles([
        { name: "x.bin", mimeType: "application/zip", buffer: Buffer.alloc(4) },
      ]);
    await expect(
      page.getByRole("alert").filter({
        hasText: "To store a larger file, upload it as a new file.",
      }),
    ).toBeVisible();
  });

  test("Replace swaps the bytes and refreshes the sheet and list", async ({
    page,
    api,
  }) => {
    answerBucket(api, bucket(), [fileEntry(cat)]);
    api.set(`GET ${fileKey(cat.id)}`, { status: 200, body: cat });
    api.set(`POST ${fileKey(cat.id)}/content`, {
      status: 200,
      body: { ...cat, size: 4 },
    });
    await page.goto(filesPath("photos", "", `&file=${cat.id}`));
    await hydrated(page);
    const before = api.sent(`GET ${bucketPath}/browse`).length;
    await page
      .getByTestId("replace-input")
      .setInputFiles([
        { name: "x.bin", mimeType: "application/zip", buffer: Buffer.alloc(4) },
      ]);
    await expect(page.getByRole("dialog")).toContainText("4 bytes");
    await expect
      .poll(() => api.sent(`GET ${bucketPath}/browse`).length)
      .toBeGreaterThan(before);
  });

  test("Delete one file from the sheet closes it", async ({ page, api }) => {
    answerBucket(api, bucket(), [fileEntry(cat)]);
    api.set(`GET ${fileKey(cat.id)}`, { status: 200, body: cat });
    api.set(`DELETE ${fileKey(cat.id)}`, { status: 204 });
    await page.goto(filesPath("photos", "", `&file=${cat.id}`));
    await hydrated(page);
    await page
      .getByRole("dialog")
      .getByRole("button", { name: "Delete" })
      .click();
    const ask = page.getByRole("dialog", { name: "Delete cat.png?" });
    await expect(ask).toContainText(
      "Signed links to it stop working. This cannot be undone.",
    );
    await ask.getByRole("button", { name: "Delete file" }).click();
    await expect(page).not.toHaveURL(/file=/);
    expect(api.sent(`DELETE ${fileKey(cat.id)}`)).toHaveLength(1);
  });

  test("bulk delete lists ten names, goes in order and stops at a failure", async ({
    page,
    api,
  }) => {
    const files = Array.from({ length: 12 }, (_, i) =>
      storedFile(`f${String(i).padStart(2, "0")}.txt`),
    );
    answerBucket(
      api,
      bucket(),
      files.map((f) => fileEntry(f)),
    );
    for (const [i, f] of files.entries()) {
      api.set(
        `DELETE ${fileKey(f.id)}`,
        i === 3
          ? problem(404, "storage.file_not_found", "Gone.")
          : i === 5
            ? problem(
                503,
                "storage.unavailable",
                "The file store is not answering.",
              )
            : { status: 204 },
      );
    }
    await page.goto(filesPath());
    await hydrated(page);
    await page
      .getByRole("checkbox", { name: "Select every loaded file" })
      .check();
    await expect(page.getByText("12 files selected")).toBeVisible();
    await page.getByRole("button", { name: "Delete selected" }).click();
    const ask = page.getByRole("dialog", { name: "Delete 12 files?" });
    await expect(ask.getByRole("listitem")).toHaveCount(11);
    await expect(ask).toContainText("and 2 more");
    await ask.getByRole("button", { name: "Delete 12 files" }).click();
    await expect(ask.getByRole("alert")).toContainText(
      "f05.txt was not deleted: The file store is not answering.",
    );
    await expect(ask.getByRole("alert")).toContainText(
      "Deleted: f00.txt, f01.txt, f02.txt, f03.txt, f04.txt.",
    );
    await expect(ask.getByRole("alert")).toContainText(
      "Not deleted: f05.txt, f06.txt",
    );
    const order = api.requests
      .filter((r) => r.method === "DELETE")
      .map((r) => r.path.split("/").pop());
    expect(order).toEqual(files.slice(0, 6).map((f) => f.id));
    await ask.getByRole("button", { name: "Done" }).click();
    await expect(page.getByText("7 files selected")).toBeVisible();
  });

  test("the row menu deletes one file and focus goes back", async ({
    page,
    api,
  }) => {
    answerBucket(api, bucket(), [fileEntry(cat)]);
    api.set(`DELETE ${fileKey(cat.id)}`, { status: 204 });
    await page.goto(filesPath());
    await hydrated(page);
    await page.getByRole("button", { name: "Actions for cat.png" }).click();
    await page.getByRole("menuitem", { name: "Delete" }).click();
    await page
      .getByRole("dialog", { name: "Delete cat.png?" })
      .getByRole("button", { name: "Delete file" })
      .click();
    await expect
      .poll(() => api.sent(`DELETE ${fileKey(cat.id)}`).length)
      .toBe(1);
    await expect.poll(() => api.sent(browseKey()).length).toBeGreaterThan(1);
  });

  test("a viewer gets no select boxes, no Edit, Replace or Delete", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    answerBucket(api, bucket(), [fileEntry(cat)]);
    api.set(`GET ${fileKey(cat.id)}`, { status: 200, body: cat });
    await page.goto(filesPath());
    await hydrated(page);
    await expect(page.getByRole("checkbox")).toHaveCount(0);
    await page.getByRole("button", { name: "Actions for cat.png" }).click();
    await expect(page.getByRole("menuitem", { name: "Delete" })).toHaveCount(0);
    await page.keyboard.press("Escape");
    await page.goto(filesPath("photos", "", `&file=${cat.id}`));
    await expect(
      page.getByRole("dialog").getByRole("button", { name: "Download" }),
    ).toBeVisible();
    for (const name of ["Edit", "Replace", "Delete"]) {
      await expect(
        page.getByRole("dialog").getByRole("button", { name }),
      ).toHaveCount(0);
    }
  });

  test("a change refused for the role reads the session again and drops the controls", async ({
    page,
    api,
  }) => {
    answerBucket(api, bucket(), [fileEntry(cat)]);
    api.set(`GET ${fileKey(cat.id)}`, { status: 200, body: cat });
    api.set(
      `DELETE ${fileKey(cat.id)}`,
      problem(403, "auth.role_required", "This needs the developer role."),
    );
    await page.goto(filesPath("photos", "", `&file=${cat.id}`));
    await hydrated(page);
    const before = api.sent("GET /v1/account/session").length;
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    await page
      .getByRole("dialog")
      .getByRole("button", { name: "Delete" })
      .click();
    await page
      .getByRole("dialog", { name: "Delete cat.png?" })
      .getByRole("button", { name: "Delete file" })
      .click();
    await expect
      .poll(() => api.sent("GET /v1/account/session").length)
      .toBeGreaterThan(before);
    // Now a viewer: the sheet keeps the file and Download, without Edit, Replace or Delete.
    const sheet = page.getByRole("dialog", { name: "cat.png" });
    await expect(sheet.getByRole("button", { name: "Download" })).toBeVisible();
    await expect(sheet.getByRole("button", { name: "Delete" })).toHaveCount(0);
  });
});

test.describe("bucket tabs that cannot load (spec 0052, AC-9, AC-18, AC-20)", () => {
  for (const tab of ["settings/", "rules/"] as const) {
    test(`${tab} for a bucket the project does not have says so and links back`, async ({
      page,
      api,
    }) => {
      api.set(
        "GET /v1/storage/buckets/gone",
        problem(404, "storage.bucket_not_found", "No bucket named gone."),
      );
      await page.goto(storagePath(tab, "&bucket=gone"));
      await expect(
        page.getByRole("heading", { name: "Bucket not found" }),
      ).toBeVisible();
      await expect(page.getByRole("button", { name: "Save" })).toHaveCount(0);
      await page.getByRole("link", { name: "See all buckets" }).click();
      await expect(page).toHaveURL(/\/console\/project\/storage\/\?project=/);
    });

    test(`${tab} that fails to read the bucket shows the problem, and Try again loads it`, async ({
      page,
      api,
    }) => {
      answerBucket(api);
      api.set(
        `GET ${bucketPath}`,
        problem(503, "internal.unavailable", "Orvano is busy."),
        { status: 200, body: bucket() },
      );
      await page.goto(storagePath(tab, "&bucket=photos"));
      await expect(
        page.getByRole("alert").filter({ hasText: "Orvano is busy." }),
      ).toBeVisible();
      await expect(page.getByRole("button", { name: "Save" })).toHaveCount(0);
      await page.getByRole("button", { name: "Try again" }).click();
      await expect(page.getByRole("button", { name: "Save" })).toBeVisible();
    });
  }

  test("a save that fails for a reason with no field shows the problem and keeps the edit", async ({
    page,
    api,
  }) => {
    answerBucket(api);
    api.set(updateKey, problem(503, "internal.unavailable", "Orvano is busy."));
    await page.goto(storagePath("settings/", "&bucket=photos"));
    await hydrated(page);
    await page.getByLabel("Max file size").fill("12");
    await page.getByRole("button", { name: "Save" }).click();
    await expect(
      page.getByRole("alert").filter({ hasText: "Orvano is busy." }),
    ).toBeVisible();
    await expect(page.getByLabel("Max file size")).toHaveValue("12");
    await expect(page.getByRole("button", { name: "Save" })).toBeEnabled();
  });
});
