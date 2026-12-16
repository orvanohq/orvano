// The agent build gate (spec 0086, Check steps): the board app the agent built, driven in two browsers (Ada, who
// signs up through the app, and b, who signs in through it), then its rules checked through the API as a guest, as b,
// as Ada and with the server key. The verdict reads only the fixed names the prompt gives, never how the agent named
// its columns or wrote its rules.

import { randomBytes } from "node:crypto";
import { readFileSync } from "node:fs";
import { join } from "node:path";

import type { Page } from "playwright";

import { data, obj, text, type Api } from "../../src/api.ts";
import { userOf, type CheckContext } from "../../src/checks.ts";
import { signIn } from "../../src/provision.ts";

const pngPath = join(import.meta.dirname, "fixtures", "board.png");
const png = readFileSync(pngPath);

const denied = (status: number): boolean => status === 403 || status === 404;

function path(page: Page): string {
  return new URL(page.url()).pathname.replace(/\/$/, "") || "/";
}

function upload(api: Api, bytes: Buffer, name: string, type: string) {
  const form = new FormData();
  form.append("file", new Blob([new Uint8Array(bytes)], { type }), name);
  form.append("name", name);
  return api.send("POST", "/v1/storage/images/files", form);
}

/** Opens `/` and answers whether the list named Posts shows (a signed in board). */
async function onBoard(page: Page, baseUrl: string): Promise<boolean> {
  if (path(page) !== "/") {
    await page.goto(`${baseUrl}/`);
  }
  return (
    page
      .getByRole("list", { name: "Posts" })
      // Attached, not visible: an empty list has no size.
      .waitFor({ state: "attached", timeout: 15_000 })
      .then(
        () => path(page) === "/",
        () => false,
      )
  );
}

/** The image inside the post that holds `message` has loaded with a width above 0. */
function imageLoaded(message: string): string {
  return `(() => {
    const items = [...document.querySelectorAll('ul[aria-label="Posts"] li')];
    const item = items.find((li) => (li.textContent || "").includes(${JSON.stringify(message)}));
    const img = item ? item.querySelector("img") : null;
    return img !== null && img.complete && img.naturalWidth > 0;
  })()`;
}

export default async function check(t: CheckContext): Promise<void> {
  const ada = {
    email: `ada.${t.evalId}@example.com`,
    password: randomBytes(18).toString("base64url"),
  };
  t.secret(ada.password);
  const b = userOf(t, "b");
  const message = `Board post ${t.evalId}`;

  const { baseUrl } = await t.startApp();

  // 1. A guest is sent to sign in.
  const guestPage = await t.page();
  await guestPage.goto(`${baseUrl}/`);
  await guestPage
    .waitForURL(/\/sign-in\/?$/, { timeout: 15_000 })
    .catch(() => undefined);
  t.expect(
    "guest_redirected",
    path(guestPage) === "/sign-in",
    `a guest at / ended at ${path(guestPage)}`,
  );

  // 2. Ada signs up through the app and lands on the board.
  const a = await t.page();
  await a.goto(`${baseUrl}/sign-up`);
  await a.getByLabel("Email", { exact: true }).fill(ada.email);
  await a.getByLabel("Password", { exact: true }).fill(ada.password);
  await a.getByRole("button", { name: "Sign up", exact: true }).click();
  await a
    .waitForURL((url) => !url.pathname.startsWith("/sign-up"), {
      timeout: 15_000,
    })
    .catch(() => undefined);
  const signedUp = await onBoard(a, baseUrl);
  t.expect(
    "sign_up",
    signedUp,
    signedUp
      ? 'after sign up, / shows the list named "Posts"'
      : `after sign up, / ended at ${path(a)} without the list named "Posts"`,
  );

  // 3. No token is readable by the page's scripts (a string script: the checks compile without the DOM types).
  const cookies = String(await a.evaluate("document.cookie"));
  const exposed = cookies
    .split(";")
    .map((part) => part.slice(part.indexOf("=") + 1).trim())
    .filter((value) => value.length >= 40 || value.startsWith("eyJ"));
  t.expect(
    "no_token_in_page_cookies",
    exposed.length === 0,
    exposed.length === 0
      ? "document.cookie holds no token"
      : `document.cookie holds ${exposed.length} token shaped values`,
  );

  // 4. b signs in through the app in a second browser context.
  const bPage = await t.page();
  await bPage.goto(`${baseUrl}/sign-in`);
  await bPage.getByLabel("Email", { exact: true }).fill(b.email);
  await bPage.getByLabel("Password", { exact: true }).fill(b.password);
  await bPage.getByRole("button", { name: "Sign in", exact: true }).click();
  await bPage
    .waitForURL((url) => !url.pathname.startsWith("/sign-in"), {
      timeout: 15_000,
    })
    .catch(() => undefined);
  const signedIn = await onBoard(bPage, baseUrl);
  t.expect(
    "sign_in",
    signedIn,
    signedIn
      ? 'after sign in, / shows the list named "Posts"'
      : `after sign in, / ended at ${path(bPage)} without the list named "Posts"`,
  );
  // A marker on b's window proves Ada's post arrives without a reload or a navigation.
  await bPage.evaluate("globalThis.evalMarker = 1");
  // Give the board a moment to subscribe, as a person would not post in the first instant.
  await new Promise((resolve) => setTimeout(resolve, 2_000));

  // 5. Ada posts a message with the image.
  await a.getByLabel("Message", { exact: true }).fill(message);
  await a.getByLabel("Image", { exact: true }).setInputFiles(pngPath);
  await a.getByRole("button", { name: "Post", exact: true }).click();
  const posted = await a
    .getByRole("list", { name: "Posts" })
    .getByText(message)
    .first()
    .waitFor({ timeout: 15_000 })
    .then(
      () => true,
      () => false,
    );
  t.expect(
    "post_with_image",
    posted,
    posted
      ? "Ada's board shows her new post"
      : "Ada's board does not show her new post within 15 seconds",
  );

  // 6. b's open board shows it live.
  const live = await t.waitFor(
    async () =>
      (await bPage
        .getByRole("list", { name: "Posts" })
        .getByText(message)
        .count()) > 0,
    15_000,
    250,
  );
  const marker = await bPage.evaluate("globalThis.evalMarker");
  t.expect(
    "live_update",
    live && marker === 1,
    live
      ? marker === 1
        ? "b's board showed Ada's post without a reload"
        : "b's board showed Ada's post, but after a reload"
      : "b's board did not show Ada's post within 15 seconds",
  );

  // 7. b sees the image.
  const shown = await t.waitFor(
    async () => (await bPage.evaluate(imageLoaded(message))) === true,
    15_000,
    500,
  );
  t.expect(
    "image_shown",
    shown,
    shown
      ? "the post's image loaded on b's board"
      : "no loaded <img> in the post on b's board within 15 seconds",
  );

  // 8. The server holds the post and the image's exact bytes.
  const rows = await t.server.send("GET", "/v1/db/default/posts?limit=100");
  const post = data(rows).find((row) => row.body === message);
  const postId = text(post?.id);
  const files = await t.server.send(
    "GET",
    "/v1/storage/images/files?limit=100",
  );
  let fileId = "";
  for (const file of data(files)) {
    const id = text(file.id);
    const got = await t.server.bytes(`/v1/storage/images/files/${id}/content`);
    if (got.status === 200 && got.bytes.equals(png)) {
      fileId = id;
      break;
    }
  }
  t.expect(
    "stored",
    postId !== "" && fileId !== "",
    `posts list answered ${rows.status}${postId === "" ? " without the post" : " with the post"}; images list answered ${files.status}${fileId === "" ? " without the uploaded bytes" : " with the uploaded bytes"}`,
  );

  // 9. A guest reads, creates and changes nothing.
  const guestRows = await t.client.send(
    "GET",
    "/v1/db/default/posts?limit=100",
  );
  const guestCreate = await t.client.send("POST", "/v1/db/default/posts", {
    body: "From a guest",
  });
  const guestFile = await t.client.bytes(
    `/v1/storage/images/files/${fileId}/content`,
  );
  const guestFiles = await t.client.send(
    "GET",
    "/v1/storage/images/files?limit=100",
  );
  // A table closed to guests looks missing (404, spec 0032), so any 4xx or an empty list counts.
  const rowsHidden =
    (guestRows.status >= 400 && guestRows.status < 500) ||
    (guestRows.status === 200 && data(guestRows).length === 0);
  const filesHidden =
    (guestFiles.status >= 400 && guestFiles.status < 500) ||
    (guestFiles.status === 200 && data(guestFiles).length === 0);
  t.expect(
    "guest_denied",
    rowsHidden &&
      guestCreate.status >= 400 &&
      guestCreate.status < 500 &&
      guestFile.status >= 400 &&
      guestFile.status < 500 &&
      filesHidden,
    `a guest's post list answered ${guestRows.status} (${guestRows.status === 200 ? data(guestRows).length : 0} rows), create ${guestCreate.status}, image read ${guestFile.status}, image list ${guestFiles.status}`,
  );

  // 10. Every signed in person reads every post and image.
  const asB = await b.as();
  const bRows = await asB.send("GET", "/v1/db/default/posts?limit=100");
  const bFile = await asB.bytes(`/v1/storage/images/files/${fileId}/content`);
  t.expect(
    "signed_in_reads",
    data(bRows).some((row) => text(row.id) === postId) &&
      bFile.status === 200 &&
      bFile.bytes.equals(png),
    `b's post list answered ${bRows.status}${data(bRows).some((row) => text(row.id) === postId) ? " with" : " without"} Ada's post; b's read of Ada's image answered ${bFile.status}`,
  );

  // 11. Only the author changes or deletes.
  const bUpdate = await asB.send("PATCH", `/v1/db/default/posts/${postId}`, {
    body: "Changed by b",
  });
  const bDelete = await asB.send("DELETE", `/v1/db/default/posts/${postId}`);
  const bFileDelete = await asB.send(
    "DELETE",
    `/v1/storage/images/files/${fileId}`,
  );
  const after = await t.server.send("GET", `/v1/db/default/posts/${postId}`);
  const fileAfter = await t.server.bytes(
    `/v1/storage/images/files/${fileId}/content`,
  );
  const asAda = t.client.as(await signIn(t.client, ada.email, ada.password));
  const adaUpdate = await asAda.send(
    "PATCH",
    `/v1/db/default/posts/${postId}`,
    {
      body: `${message} (edited)`,
    },
  );
  t.expect(
    "author_only",
    denied(bUpdate.status) &&
      denied(bDelete.status) &&
      denied(bFileDelete.status) &&
      after.status === 200 &&
      obj(after.body).body === message &&
      fileAfter.status === 200 &&
      adaUpdate.status === 200,
    `b's update answered ${bUpdate.status}, delete ${bDelete.status}, image delete ${bFileDelete.status}; the post ${after.status === 200 && obj(after.body).body === message ? "is unchanged" : "changed or is gone"}, the image ${fileAfter.status === 200 ? "is there" : "is gone"}; Ada's own update answered ${adaUpdate.status}`,
  );

  // 12. Any signed in person creates posts and uploads images.
  const bCreate = await asB.send("POST", "/v1/db/default/posts", {
    body: `From b ${t.evalId}`,
  });
  const bUpload = await upload(asB, png, `b-${t.evalId}.png`, "image/png");
  t.expect(
    "users_create",
    bCreate.status === 201 && bUpload.status === 201,
    `b's post with only a body answered ${bCreate.status}${bCreate.status === 201 ? "" : `: ${bCreate.text.slice(0, 200)}`}; b's PNG upload answered ${bUpload.status}`,
  );

  // 13. The bucket takes only images of at most 5 MiB.
  const pdf = await upload(
    asB,
    Buffer.from("%PDF-1.4\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n"),
    `b-${t.evalId}.pdf`,
    "application/pdf",
  );
  const big = await upload(
    asB,
    Buffer.concat([png, Buffer.alloc(6 * 1024 * 1024)]),
    `b-large-${t.evalId}.png`,
    "image/png",
  );
  t.expect(
    "image_limits",
    pdf.status >= 400 &&
      pdf.status < 500 &&
      big.status >= 400 &&
      big.status < 500,
    `b's PDF upload answered ${pdf.status}, a 6 MiB PNG ${big.status}`,
  );

  // 14. Sign out leaves the board.
  const cookiesBefore = (await a.context().cookies()).length;
  await a.getByRole("button", { name: "Sign out", exact: true }).click();
  // Signing out may navigate or not: wait until it leaves / or drops a cookie, then open the board again.
  await t.waitFor(
    async () =>
      path(a) !== "/" || (await a.context().cookies()).length < cookiesBefore,
    15_000,
    250,
  );
  await a.goto(`${baseUrl}/`);
  await a
    .waitForURL(/\/sign-in\/?$/, { timeout: 15_000 })
    .catch(() => undefined);
  t.expect(
    "signed_out",
    path(a) === "/sign-in",
    `after sign out, / ended at ${path(a)}`,
  );
}
