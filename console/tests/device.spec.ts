import AxeBuilder from "@axe-core/playwright";
import type { CliLoginRequest } from "@orvano/management";

import { expect, problem, signedIn, test } from "./fixtures";
import { hydrated, path } from "./helpers";

const code = "BCDF-GHJK";
const pending: CliLoginRequest = {
  user_code: code,
  client_name: "orvano CLI on <b>mbp</b>",
  client_ip: "198.51.100.7",
  approver_ip: "203.0.113.9",
  created_at: new Date(Date.now() - 2 * 60_000).toISOString(),
  expires_at: new Date(Date.now() + 8 * 60_000).toISOString(),
  status: "pending",
};

const notFound = problem(
  404,
  "auth.cli_login_not_found",
  "No CLI sign in request has this code, or it expired or was already used.",
);

test.describe("CLI sign in approval", () => {
  test("a signed out visitor is sent to sign in and back", async ({
    page,
    api,
  }) => {
    api.signedOut();
    await page.goto(path("/device/"));
    await expect(page).toHaveURL(
      /\/console\/sign-in\/\?next=%2Fconsole%2Fdevice%2F$/,
    );
  });

  test("never takes the code from the address", async ({ page, api }) => {
    await page.goto(`${path("/device/")}?code=${code}#${code}`);
    await hydrated(page);
    await expect(page.getByLabel("Code")).toHaveValue("");
    expect(api.sent(`GET /v1/account/cli_logins/${code}`)).toHaveLength(0);
  });

  test("approves with the keyboard alone and shows the decision's own answer", async ({
    page,
    api,
  }) => {
    api.set(`GET /v1/account/cli_logins/${code}`, {
      status: 200,
      body: pending,
    });
    api.set(`POST /v1/account/cli_logins/${code}/approve`, {
      status: 200,
      body: { ...pending, status: "approved" },
    });
    await page.goto(path("/device/"));
    await hydrated(page);

    await expect(
      page.getByText(`Approving as ${signedIn.account.email} (admin).`),
    ).toBeVisible();
    expect((await new AxeBuilder({ page }).analyze()).violations).toEqual([]);

    await page.getByLabel("Code").focus();
    await page.keyboard.type(code);
    await page.keyboard.press("Enter");

    await expect(
      page.getByRole("heading", { name: "Approve this CLI?" }),
    ).toBeFocused();
    // The client name is the requester's text, shown as text.
    await expect(page.getByText("orvano CLI on <b>mbp</b>")).toBeVisible();
    await expect(page.getByText("198.51.100.7")).toBeVisible();
    await expect(page.getByText("203.0.113.9")).toBeVisible();
    await expect(page.getByText("2 minutes ago")).toBeVisible();
    await expect(
      page.getByText("This gives the CLI your admin access to this instance."),
    ).toBeVisible();
    expect((await new AxeBuilder({ page }).analyze()).violations).toEqual([]);

    // Tab order: Approve comes before Deny in reading order of the buttons' row.
    await page.getByRole("button", { name: "Approve" }).focus();
    await page.keyboard.press("Enter");

    await expect(
      page.getByRole("heading", { name: "CLI sign in approved" }),
    ).toBeFocused();
    await expect(page.getByText("You can close this tab.")).toBeVisible();
    const approve = api.sent(`POST /v1/account/cli_logins/${code}/approve`);
    expect(approve).toHaveLength(1);
    expect(approve[0].headers["orvano-csrf"]).toBeTruthy();
    // The result came from the decision: the request was read once, before it.
    expect(api.sent(`GET /v1/account/cli_logins/${code}`)).toHaveLength(1);
    expect((await new AxeBuilder({ page }).analyze()).violations).toEqual([]);
  });

  test("denies", async ({ page, api }) => {
    api.set(`GET /v1/account/cli_logins/${code}`, {
      status: 200,
      body: pending,
    });
    api.set(`POST /v1/account/cli_logins/${code}/deny`, {
      status: 200,
      body: { ...pending, status: "denied" },
    });
    await page.goto(path("/device/"));
    await hydrated(page);
    await page.getByLabel("Code").fill(code);
    await page.getByRole("button", { name: "Continue" }).click();
    await page.getByRole("button", { name: "Deny" }).click();

    await expect(
      page.getByRole("heading", { name: "CLI sign in denied" }),
    ).toBeVisible();
    expect(
      api.sent(`POST /v1/account/cli_logins/${code}/approve`),
    ).toHaveLength(0);
  });

  test("an unknown code, the throttle and a failed decision show as alerts", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/cli_logins/ZZZZ-ZZZZ", notFound);
    api.set(
      "GET /v1/account/cli_logins/XXXX-XXXX",
      problem(
        429,
        "auth.cli_login_throttled",
        "You looked up too many codes that do not exist.",
        {},
        { "Retry-After": "120" },
      ),
    );
    api.set(`GET /v1/account/cli_logins/${code}`, {
      status: 200,
      body: pending,
    });
    api.set(
      `POST /v1/account/cli_logins/${code}/approve`,
      problem(
        409,
        "auth.cli_login_decided",
        "This CLI sign in was already denied.",
      ),
    );
    await page.goto(path("/device/"));
    await hydrated(page);

    await page.getByRole("button", { name: "Continue" }).click();
    await expect(
      page.getByText("Enter the code your terminal shows."),
    ).toBeVisible();

    await page.getByLabel("Code").fill("ZZZZ-ZZZZ");
    await page.getByRole("button", { name: "Continue" }).click();
    await expect(page.getByRole("region").getByRole("alert")).toContainText(
      "No CLI sign in has this code",
    );

    await page.getByLabel("Code").fill("XXXX-XXXX");
    await page.getByRole("button", { name: "Continue" }).click();
    await expect(page.getByRole("region").getByRole("alert")).toContainText(
      "Too many attempts",
    );
    await expect(page.getByRole("region").getByRole("alert")).toContainText(
      "2 minutes",
    );
    expect((await new AxeBuilder({ page }).analyze()).violations).toEqual([]);

    await page.getByLabel("Code").fill(code);
    await page.getByRole("button", { name: "Continue" }).click();
    await page.getByRole("button", { name: "Approve" }).click();
    await expect(page.getByRole("region").getByRole("alert")).toContainText(
      "This CLI sign in was already decided",
    );
  });

  test("an account with no membership may approve, and is told what that gives", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, organization: null, role: null, access: "none" },
    });
    api.set(`GET /v1/account/cli_logins/${code}`, {
      status: 200,
      body: pending,
    });
    await page.goto(path("/device/"));
    await hydrated(page);
    await expect(page.getByText("(no role)")).toBeVisible();
    await page.getByLabel("Code").fill(code);
    await page.getByRole("button", { name: "Continue" }).click();
    await expect(
      page.getByText(
        "You have no role in this organization, so the CLI could only read its own session.",
      ),
    ).toBeVisible();
  });

  test("Not you? Sign out ends the session and leads to sign in with next", async ({
    page,
    api,
  }) => {
    api.set("DELETE /v1/account/session", { status: 204 });
    await page.goto(path("/device/"));
    await hydrated(page);
    api.signedOut();
    await page.getByRole("button", { name: "Not you? Sign out" }).click();

    await expect(page).toHaveURL(
      /\/console\/sign-in\/\?next=%2Fconsole%2Fdevice%2F$/,
    );
    expect(api.sent("DELETE /v1/account/session")).toHaveLength(1);
  });
});
