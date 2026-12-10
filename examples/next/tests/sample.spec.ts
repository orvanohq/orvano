import AxeBuilder from "@axe-core/playwright";
import { expect, test, type BrowserContext, type Page } from "@playwright/test";

import { server, skipReason } from "./server";

test.skip(server === undefined, skipReason);

// The private alpha gate (spec 0040, AC-9) runs only the tests tagged @gate, against a fresh server with no Mailpit.
const gate = { tag: "@gate" };

const accessName = "__Host-orvano_access";
const refreshName = "__Host-orvano_refresh";

function account(): { email: string; password: string } {
  const id = crypto.randomUUID().slice(0, 12);
  return {
    email: `next-${id}@example.com`,
    password: `pw-${crypto.randomUUID()}`,
  };
}

async function sessionCookies(context: BrowserContext) {
  const cookies = await context.cookies();
  return {
    access: cookies.find((c) => c.name === accessName),
    refresh: cookies.find((c) => c.name === refreshName),
  };
}

async function submitPassword(
  page: Page,
  form: "Sign in" | "Create an account",
  user: { email: string; password: string },
) {
  await page.goto("/sign-in");
  const section = page.getByRole("region", { name: form, exact: true });
  await section.getByLabel("Email").fill(user.email);
  await section.getByLabel("Password").fill(user.password);
  await section.getByRole("button").click();
}

async function signUp(
  page: Page,
): Promise<{ email: string; password: string }> {
  const user = account();
  await submitPassword(page, "Create an account", user);
  await expect(page).toHaveURL(/\/account$/);
  await expect(page.getByTestId("server-email")).toHaveText(user.email);
  return user;
}

/** Waits up to 15 seconds for the email to `to` and answers the first link in it that carries `orvano_token`. */
async function waitForLink(mailpit: string, to: string): Promise<string> {
  const deadline = Date.now() + 15_000;
  while (Date.now() < deadline) {
    const search = (await (
      await fetch(
        `${mailpit}/api/v1/search?query=${encodeURIComponent(`to:"${to}"`)}`,
      )
    ).json()) as { messages?: { ID: string }[] };
    const id = search.messages?.[0]?.ID;
    if (id !== undefined) {
      const message = (await (
        await fetch(`${mailpit}/api/v1/message/${id}`)
      ).json()) as {
        Text?: string;
        HTML?: string;
      };
      const found = `${message.Text ?? ""} ${message.HTML ?? ""}`.match(
        /https?:\/\/[^\s"'<>]+orvano_token=[^\s"'<>]+/,
      );
      if (found !== null) {
        return found[0].replaceAll("&amp;", "&");
      }
    }
    await new Promise((resolve) => setTimeout(resolve, 250));
  }
  throw new Error(
    `No email with a link reached ${to} in Mailpit within 15 seconds.`,
  );
}

test(
  "password sign up lands on /account with cookies no page can read and no refresh token in any answer",
  gate,
  async ({ page, context }) => {
    const bodies: string[] = [];
    page.on("response", async (response) => {
      const type = response.headers()["content-type"] ?? "";
      if (
        type.includes("text/html") ||
        type.includes("text/x-component") ||
        type.includes("json")
      ) {
        bodies.push(await response.text().catch(() => ""));
      }
    });

    const user = await signUp(page);

    const { access, refresh } = await sessionCookies(context);
    for (const cookie of [access, refresh]) {
      expect(cookie).toBeDefined();
      expect(cookie!.httpOnly).toBe(true);
      expect(cookie!.secure).toBe(true);
      expect(cookie!.sameSite).toBe("Lax");
      expect(cookie!.path).toBe("/");
      expect(cookie!.domain).toBe("app.localhost");
    }
    expect(await page.evaluate(() => document.cookie)).not.toContain("orvano");

    await expect(page.getByTestId("client-status")).toHaveText(
      `useSession: signed in as ${user.email}`,
    );
    await page
      .getByRole("button", { name: "Read the session in the browser" })
      .click();
    await expect(page.getByTestId("client-read")).toHaveText(
      `Read in the browser: ${user.email}`,
    );

    expect(bodies.length).toBeGreaterThan(0);
    for (const body of bodies) {
      expect(body).not.toContain(refresh!.value);
    }
  },
);

for (const path of ["/account", "/about"]) {
  test(`a missing access cookie is refreshed by the proxy on ${path}, never cached`, async ({
    page,
    context,
  }) => {
    const user = await signUp(page);
    const before = await sessionCookies(context);
    await context.clearCookies({ name: accessName });

    const response = await page.goto(path);

    expect(response?.headers()["cache-control"]).toContain("private, no-store");
    const after = await sessionCookies(context);
    expect(after.access).toBeDefined();
    expect(after.refresh?.value).not.toBe(before.refresh?.value);
    await page.goto("/");
    await expect(page.getByTestId("home-status")).toHaveText(
      `Signed in as ${user.email}.`,
    );
  });
}

test(
  "sign out clears both cookies and /account then sends you to sign in",
  gate,
  async ({ page, context }) => {
    await signUp(page);
    await expect(page.getByTestId("client-status")).toContainText("signed in");

    await page.getByRole("button", { name: "Sign out", exact: true }).click();

    await expect(page).toHaveURL(/\/sign-in$/);
    const { access, refresh } = await sessionCookies(context);
    expect(access).toBeUndefined();
    expect(refresh).toBeUndefined();
    await page.goto("/account");
    await expect(page).toHaveURL(/\/sign-in$/);
  },
);

test("with the access cookie gone, the sign out button still clears both cookies", async ({
  page,
  context,
}) => {
  await signUp(page);
  await expect(page.getByTestId("client-status")).toContainText("signed in");
  await context.clearCookies({ name: accessName });

  await page.getByRole("button", { name: "Sign out", exact: true }).click();

  await expect(page).toHaveURL(/\/sign-in$/);
  const { access, refresh } = await sessionCookies(context);
  expect(access).toBeUndefined();
  expect(refresh).toBeUndefined();
});

test("a wrong password shows the error from Orvano", gate, async ({ page }) => {
  await submitPassword(page, "Sign in", account());

  await expect(
    page.getByRole("region", { name: "Sign in" }).getByRole("alert"),
  ).not.toBeEmpty();
  await expect(page).toHaveURL(/\/sign-in$/);
});

test("a magic link from the email signs in through /auth/confirm and its button", async ({
  page,
}) => {
  test.skip(
    server?.mailpit_url === undefined,
    "the server file names no Mailpit",
  );
  const user = account();
  await page.goto("/sign-in");
  const section = page.getByRole("region", { name: "Email me a sign in link" });
  await section.getByLabel("Email").fill(user.email);
  await section.getByRole("button").click();
  await expect(section.getByRole("status")).toHaveText(
    "Check your email for the link.",
  );

  const link = await waitForLink(server!.mailpit_url!, user.email);
  expect(new URL(link).pathname).toBe("/auth/confirm");
  await page.goto(link);
  await expect(
    page.getByRole("heading", { name: "Finish signing in" }),
  ).toBeVisible();
  await page.getByRole("button", { name: "Sign in" }).click();

  await expect(page).toHaveURL(/\/account$/);
  await expect(page.getByTestId("server-email")).toHaveText(user.email);
});

test("signing out everywhere ends the session in another browser", async ({
  page,
  browser,
}) => {
  const user = await signUp(page);
  const other = await browser.newContext();
  const otherPage = await other.newPage();
  await submitPassword(otherPage, "Sign in", user);
  await expect(otherPage).toHaveURL(/\/account$/);

  await page.getByRole("button", { name: "Sign out everywhere" }).click();
  await expect(page).toHaveURL(/\/$/);
  await expect(page.getByTestId("home-status")).toHaveText(
    "You are signed out.",
  );

  await otherPage.goto("/account");
  await expect(otherPage).toHaveURL(/\/sign-in$/);
  await other.close();
});

test("every page passes axe", gate, async ({ page }) => {
  const paths = [
    "/",
    "/about",
    "/sign-in",
    "/auth/confirm?orvano_token=x&orvano_action=magic_link",
  ];
  for (const path of paths) {
    await page.goto(path);
    const results = await new AxeBuilder({ page })
      .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"])
      .analyze();
    expect(results.violations, path).toEqual([]);
  }
  await signUp(page);
  await expect(page.getByTestId("client-status")).toContainText("signed in");
  const results = await new AxeBuilder({ page })
    .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"])
    .analyze();
  expect(results.violations, "/account").toEqual([]);
});

test(
  "the typed notes page lists, adds, toggles and deletes the user's own notes (spec 0036, AC-16)",
  gate,
  async ({ page }) => {
    await page.goto("/notes");
    await expect(page).toHaveURL(/\/sign-in$/);

    await signUp(page);
    await page.goto("/notes");
    await expect(page.getByText("No notes yet.")).toBeVisible();

    for (const title of ["Buy milk", "Call Ada"]) {
      await page.getByLabel("New note").fill(title);
      await page.getByRole("button", { name: "Add note" }).click();
      await expect(page.getByRole("list", { name: "Notes" })).toContainText(
        title,
      );
    }
    const notes = page
      .getByRole("list", { name: "Notes" })
      .getByRole("listitem");
    await expect(notes).toHaveCount(2);
    await expect(notes.first()).toContainText("Buy milk");

    await page.getByRole("button", { name: "Mark done: Buy milk" }).click();
    await expect(notes.first()).toContainText("Done");
    await expect(
      page.getByRole("button", { name: "Reopen: Buy milk" }),
    ).toBeVisible();

    const results = await new AxeBuilder({ page })
      .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"])
      .analyze();
    expect(results.violations, "/notes").toEqual([]);

    await page.getByRole("button", { name: "Delete: Call Ada" }).click();
    await expect(notes).toHaveCount(1);
    await page.getByRole("button", { name: "Delete: Buy milk" }).click();
    await expect(page.getByText("No notes yet.")).toBeVisible();
  },
);

test(
  "another user sees none of your notes (owner rule)",
  gate,
  async ({ page, browser }) => {
    await signUp(page);
    await page.goto("/notes");
    await page.getByLabel("New note").fill("Only mine");
    await page.getByRole("button", { name: "Add note" }).click();
    await expect(page.getByRole("list", { name: "Notes" })).toContainText(
      "Only mine",
    );

    const other = await browser.newContext();
    const otherPage = await other.newPage();
    await signUp(otherPage);
    await otherPage.goto("/notes");
    await expect(otherPage.getByText("No notes yet.")).toBeVisible();
    await expect(otherPage.getByText("Only mine")).toHaveCount(0);
    await other.close();
  },
);

test("the notes page shows a note added on another device without a reload (spec 0048, AC-18)", async ({
  page,
  browser,
}) => {
  const user = await signUp(page);
  await page.goto("/notes");
  await expect(page.getByRole("status")).toHaveText("Live");

  const other = await browser.newContext();
  const otherPage = await other.newPage();
  await submitPassword(otherPage, "Sign in", user);
  await expect(otherPage).toHaveURL(/\/account$/);
  await otherPage.goto("/notes");
  await otherPage.getByLabel("New note").fill("From the laptop");
  await otherPage.getByRole("button", { name: "Add note" }).click();
  await expect(otherPage.getByRole("list", { name: "Notes" })).toContainText(
    "From the laptop",
  );

  // The first page never reloads: its realtime channel tells it to render again.
  await expect(page.getByRole("list", { name: "Notes" })).toContainText(
    "From the laptop",
  );
  await other.close();
});
