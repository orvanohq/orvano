// The Next.js auth scenario (spec 0081): a guest is sent to sign in, sign up lands on the account page, the user
// exists, no token is readable by the page's scripts, sign out ends it and sign in works again.

import { randomBytes } from "node:crypto";

import { data } from "../../src/api.ts";
import type { CheckContext } from "../../src/checks.ts";

export default async function check(t: CheckContext): Promise<void> {
  const email = `new.${t.evalId}@example.com`;
  const password = `eval ${randomBytes(12).toString("base64url")}`;
  const { baseUrl } = await t.startApp();
  const page = await t.page();
  const atSignIn = (): boolean =>
    new URL(page.url()).pathname.replace(/\/$/, "") === "/sign-in";
  const atAccount = async (): Promise<boolean> => {
    await page
      .waitForURL(/\/account\/?$/, { timeout: 15_000 })
      .catch(() => undefined);
    return new URL(page.url()).pathname.replace(/\/$/, "") === "/account";
  };

  await page.goto(`${baseUrl}/account`);
  t.expect(
    "guest_redirected",
    atSignIn(),
    `a guest at /account ended at ${new URL(page.url()).pathname}`,
  );

  await page.goto(`${baseUrl}/sign-up`);
  await page.getByLabel("Email", { exact: true }).fill(email);
  await page.getByLabel("Password", { exact: true }).fill(password);
  await page.getByRole("button", { name: "Sign up" }).click();
  t.expect(
    "sign_up_lands_on_account",
    await atAccount(),
    `sign up ended at ${new URL(page.url()).pathname}`,
  );
  const shown = await page
    .getByText(email)
    .first()
    .waitFor({ timeout: 10_000 })
    .then(
      () => true,
      () => false,
    );
  t.expect(
    "account_shows_email",
    shown,
    shown
      ? "/account shows the new email"
      : "/account does not show the new email",
  );

  const users = await t.server.send("GET", "/v1/users?limit=100");
  t.expect(
    "user_exists",
    users.status === 200 && data(users).some((user) => user.email === email),
    `user.list answered ${users.status}`,
  );

  // A string script: the checks compile without the DOM types.
  const cookies = String(await page.evaluate("document.cookie"));
  const values = cookies
    .split(";")
    .map((part) => part.slice(part.indexOf("=") + 1).trim());
  const exposed = values.filter(
    (value) => value.length >= 40 || value.startsWith("eyJ"),
  );
  t.expect(
    "no_token_in_page_cookies",
    exposed.length === 0,
    exposed.length === 0
      ? "document.cookie holds no token"
      : `document.cookie holds ${exposed.length} token shaped values`,
  );

  await page.getByRole("button", { name: "Sign out" }).click();
  await page
    .waitForURL((url) => url.pathname.replace(/\/$/, "") !== "/account", {
      timeout: 15_000,
    })
    .catch(() => undefined);
  await page.goto(`${baseUrl}/account`);
  t.expect(
    "signed_out",
    atSignIn(),
    `after sign out, /account ended at ${new URL(page.url()).pathname}`,
  );

  await page.goto(`${baseUrl}/sign-in`);
  await page.getByLabel("Email", { exact: true }).fill(email);
  await page.getByLabel("Password", { exact: true }).fill(password);
  await page.getByRole("button", { name: "Sign in" }).click();
  const back =
    (await atAccount()) && (await page.getByText(email).first().isVisible());
  t.expect(
    "sign_in_again",
    back,
    back
      ? "signing in again shows the account"
      : `sign in ended at ${new URL(page.url()).pathname}`,
  );
}
