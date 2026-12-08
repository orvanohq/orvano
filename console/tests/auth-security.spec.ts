import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import type { SecuritySettings } from "@orvano/management";

import {
  expect,
  problem,
  sampleProject,
  sampleSecurity,
  signedIn,
  test,
} from "./fixtures";
import { hydrated, projectPath } from "./helpers";

const security = projectPath("/project/auth/security/");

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

function section(page: Page) {
  return page.getByRole("region", { name: "Security" });
}

test.describe("auth, security settings (spec 0026, AC-17)", () => {
  test("the tab strip marks Security, the rail keeps Auth, and the values load", async ({
    page,
    api,
  }) => {
    await page.goto(security);
    await hydrated(page);
    await expect(page).toHaveTitle("Auth security · Orvano");
    await expect(page.getByRole("heading", { level: 1 })).toHaveText("Auth");

    const tabs = page.getByRole("navigation", { name: "Auth pages" });
    await expect(tabs.getByRole("link", { name: "Security" })).toHaveAttribute(
      "aria-current",
      "page",
    );
    await expect(
      tabs.getByRole("link", { name: "Emails" }),
    ).not.toHaveAttribute("aria-current");
    await expect(
      page
        .getByRole("navigation", { name: "Project" })
        .getByRole("link", { name: "Auth" }),
    ).toHaveAttribute("aria-current", "page");

    const s = section(page);
    await expect(
      s.getByLabel("Sign ins per address: requests", { exact: true }),
    ).toHaveValue("30");
    await expect(
      s.getByLabel("Sign ins per address: window", { exact: true }),
    ).toHaveText("5 minutes");
    // A window the six choices do not hold shows as itself.
    await expect(
      s.getByLabel("Passcode tries per email: window", { exact: true }),
    ).toHaveText("Custom (20 minutes)");
    await expect(
      s.getByLabel("Failed sign ins before the lock", { exact: true }),
    ).toHaveValue("5");
    await expect(
      s.getByLabel("Minimum password length", { exact: true }),
    ).toHaveValue("8");
    await expect(
      s.getByRole("checkbox", {
        name: "Refuse passwords found in known data breaches",
      }),
    ).toBeChecked();
    await expect(s.getByText("Changed", { exact: true })).toHaveCount(1);
    await expect(
      s.getByRole("button", {
        name: "Reset Passcode tries per email to the default",
      }),
    ).toBeEnabled();
    await expect(
      s.getByRole("button", {
        name: "Reset Sign ins per address to the default",
      }),
    ).toBeDisabled();
    await expect(s.getByRole("button", { name: "Save" })).toBeDisabled();
    expect(
      api.sent("GET /v1/auth/security_settings")[0]!.headers["orvano-project"],
    ).toBe(sampleProject.id);

    await tabs.getByRole("link", { name: "Emails" }).click();
    await expect(page).toHaveTitle("Auth emails · Orvano");
    await expect(
      page
        .getByRole("navigation", { name: "Auth pages" })
        .getByRole("link", { name: "Emails" }),
    ).toHaveAttribute("aria-current", "page");
  });

  test("Save sends only the changed values and shows the saved settings", async ({
    page,
    api,
  }) => {
    const saved: SecuritySettings = {
      ...sampleSecurity,
      limits: {
        ...sampleSecurity.limits,
        sign_in_per_ip: { max: 50, window_seconds: 3600, is_default: false },
      },
      password_min_length: { value: 12, is_default: false },
      breached_password_check: {
        value: false,
        is_default: false,
        available: true,
      },
    };
    api.set("PATCH /v1/auth/security_settings", { status: 200, body: saved });
    await page.goto(security);
    await hydrated(page);
    const s = section(page);

    await s
      .getByLabel("Sign ins per address: requests", { exact: true })
      .fill("50");
    await s.getByLabel("Sign ins per address: window", { exact: true }).click();
    await page.getByRole("option", { name: "1 hour" }).click();
    await s.getByLabel("Minimum password length", { exact: true }).fill("12");
    await s
      .getByRole("checkbox", {
        name: "Refuse passwords found in known data breaches",
      })
      .click();
    await s.getByRole("button", { name: "Save" }).click();

    await expect(s.getByRole("status")).toHaveText("Saved.");
    const sent = api.sent("PATCH /v1/auth/security_settings");
    expect(sent).toHaveLength(1);
    expect(sent[0]!.body).toEqual({
      limits: { sign_in_per_ip: { max: 50, window_seconds: 3600 } },
      password_min_length: 12,
      breached_password_check: false,
    });
    expect(sent[0]!.headers["orvano-csrf"]).toBe(signedIn.csrf_token);
    await expect(s.getByText("Changed", { exact: true })).toHaveCount(4);
    await expect(s.getByRole("button", { name: "Save" })).toBeDisabled();
  });

  test("a value out of range is refused before anything is sent", async ({
    page,
    api,
  }) => {
    await page.goto(security);
    await hydrated(page);
    const s = section(page);
    await s
      .getByLabel("Sign ups per email: requests", { exact: true })
      .fill("0");
    await s.getByLabel("Minimum password length", { exact: true }).fill("65");
    await s.getByRole("button", { name: "Save" }).click();

    await expect(
      s.getByLabel("Sign ups per email: requests", { exact: true }),
    ).toHaveAttribute("aria-invalid", "true");
    await expect(s.getByText("Enter a number from 1 to 10,000.")).toBeVisible();
    await expect(s.getByText("Enter a number from 8 to 64.")).toBeVisible();
    expect(api.sent("PATCH /v1/auth/security_settings")).toHaveLength(0);
  });

  test("a server field error lands on its field", async ({ page, api }) => {
    api.set(
      "PATCH /v1/auth/security_settings",
      problem(400, "request.validation_failed", "The request is not valid.", {
        errors: [
          {
            in: "body",
            field: "sign_in_lock.max_failures",
            code: "out_of_range",
            detail: "max_failures must be from 1 to 100.",
          },
        ],
      }),
    );
    await page.goto(security);
    await hydrated(page);
    const s = section(page);
    await s
      .getByLabel("Failed sign ins before the lock", { exact: true })
      .fill("7");
    await s.getByRole("button", { name: "Save" }).click();
    await expect(
      s.getByText("max_failures must be from 1 to 100."),
    ).toBeVisible();
    await expect(
      s.getByLabel("Failed sign ins before the lock", { exact: true }),
    ).toHaveAttribute("aria-invalid", "true");
  });

  test("Reset sends null for that row only and keeps other edits", async ({
    page,
    api,
  }) => {
    const reset: SecuritySettings = {
      ...sampleSecurity,
      limits: {
        ...sampleSecurity.limits,
        passcode_per_email: { max: 10, window_seconds: 900, is_default: true },
      },
    };
    api.set("PATCH /v1/auth/security_settings", { status: 200, body: reset });
    await page.goto(security);
    await hydrated(page);
    const s = section(page);

    await s.getByLabel("Minimum password length", { exact: true }).fill("10");
    await s
      .getByRole("button", {
        name: "Reset Passcode tries per email to the default",
      })
      .click();

    await expect(s.getByRole("status")).toHaveText(
      "Passcode tries per email is back to the instance default.",
    );
    expect(api.sent("PATCH /v1/auth/security_settings")[0]!.body).toEqual({
      limits: { passcode_per_email: null },
    });
    await expect(
      s.getByLabel("Passcode tries per email: window", { exact: true }),
    ).toHaveText("15 minutes");
    await expect(s.getByText("Changed", { exact: true })).toHaveCount(0);
    // The button turns off at the default; focus stays in the row.
    await expect(
      s.getByLabel("Passcode tries per email: requests", { exact: true }),
    ).toBeFocused();
    await expect(
      s.getByLabel("Minimum password length", { exact: true }),
    ).toHaveValue("10");
    await expect(s.getByRole("button", { name: "Save" })).toBeEnabled();
  });

  test("a viewer reads every value with the controls off", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    await page.goto(security);
    await hydrated(page);
    const s = section(page);
    await expect(
      s.getByText(
        "You can read these settings. Developers and admins can change them.",
      ),
    ).toBeVisible();
    await expect(
      s.getByLabel("Sign ins per address: requests", { exact: true }),
    ).toHaveValue("30");
    await expect(
      s.getByLabel("Sign ins per address: requests", { exact: true }),
    ).toBeDisabled();
    await expect(
      s.getByLabel("Sign ins per address: window", { exact: true }),
    ).toBeDisabled();
    await expect(
      s.getByRole("checkbox", {
        name: "Refuse passwords found in known data breaches",
      }),
    ).toBeDisabled();
    await expect(
      s.getByRole("button", {
        name: "Reset Passcode tries per email to the default",
      }),
    ).toBeDisabled();
    await expect(s.getByRole("button", { name: "Save" })).toBeDisabled();
    await axe(page);
  });

  test("says when the instance has the breached password check off", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/auth/security_settings", {
      status: 200,
      body: {
        ...sampleSecurity,
        breached_password_check: {
          value: true,
          is_default: true,
          available: false,
        },
      },
    });
    await page.goto(security);
    await hydrated(page);
    await expect(
      section(page).getByText(
        "The breached password check is off for this instance",
      ),
    ).toBeVisible();
  });

  for (const colorScheme of ["light", "dark"] as const) {
    test(`passes axe in ${colorScheme}`, async ({ page }) => {
      await page.emulateMedia({ colorScheme });
      await page.goto(security);
      await hydrated(page);
      await expect(page.locator("html")).toHaveAttribute(
        "data-theme",
        colorScheme,
      );
      await expect(
        section(page).getByLabel("Sign ins per address: requests", {
          exact: true,
        }),
      ).toHaveValue("30");
      await axe(page);
    });
  }
});
