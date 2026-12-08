import AxeBuilder from "@axe-core/playwright";
import type { Page } from "@playwright/test";

import type { OAuthProvider } from "@orvano/management";

import {
  expect,
  page as pageOf,
  problem,
  sampleProject,
  sampleSignInMethods,
  signedIn,
  test,
  unconfiguredProvider,
} from "./fixtures";
import { hydrated, projectPath } from "./helpers";

const methods = projectPath("/project/auth/sign-in-methods/");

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

function region(page: Page, name: string) {
  return page.getByRole("region", { name, exact: true });
}

const savedGoogle: OAuthProvider = {
  ...unconfiguredProvider("google"),
  configured: true,
  enabled: true,
  client_id: "123.apps.googleusercontent.com",
  native_client_ids: ["ios.apps.googleusercontent.com"],
  has_secret: true,
  created_at: "2026-12-06T10:00:00.000000Z",
  updated_at: "2026-12-06T10:00:00.000000Z",
};

const savedApple: OAuthProvider = {
  ...unconfiguredProvider("apple"),
  configured: true,
  enabled: false,
  client_id: "com.example.web",
  apple_team_id: "ABCDE12345",
  apple_key_id: "KEY1234567",
  has_secret: true,
  created_at: "2026-12-06T10:00:00.000000Z",
  updated_at: "2026-12-06T10:00:00.000000Z",
};

test.describe("auth, sign in methods (spec 0027, AC-19)", () => {
  test("the switches load on, and Save sends only the changed ones", async ({
    page,
    api,
  }) => {
    api.set("PATCH /v1/auth/sign_in_methods", {
      status: 200,
      body: {
        ...sampleSignInMethods,
        magic_link: false,
        sign_up: false,
        updated_at: "2026-12-07T10:00:00.000000Z",
      },
    });
    await page.goto(methods);
    await hydrated(page);
    await expect(page).toHaveTitle("Sign in methods · Orvano");
    await expect(
      page
        .getByRole("navigation", { name: "Auth pages" })
        .getByRole("link", { name: "Sign in methods" }),
    ).toHaveAttribute("aria-current", "page");

    const s = region(page, "Email sign in");
    for (const name of [
      "Email and password",
      "Magic link",
      "Passcode",
      "New sign ups",
    ]) {
      await expect(s.getByRole("switch", { name })).toBeChecked();
    }
    await expect(
      s.getByText("Users sign in with a link sent to their email."),
    ).toBeVisible();
    const save = s.getByRole("button", { name: "Save" });
    await expect(save).toBeDisabled();

    await s.getByRole("switch", { name: "Magic link" }).click();
    await s.getByRole("switch", { name: "New sign ups" }).click();
    await save.click();

    await expect(s.getByRole("status")).toHaveText("Saved.");
    const sent = api.sent("PATCH /v1/auth/sign_in_methods");
    expect(sent).toHaveLength(1);
    expect(sent[0]!.body).toEqual({ magic_link: false, sign_up: false });
    expect(sent[0]!.headers["orvano-project"]).toBe(sampleProject.id);
    expect(sent[0]!.headers["orvano-csrf"]).toBe(signedIn.csrf_token);
    await expect(
      s.getByRole("switch", { name: "Magic link" }),
    ).not.toBeChecked();
    await expect(save).toBeDisabled();
  });

  test("the Google card: not set up, a field error on its field, then saved", async ({
    page,
    api,
  }) => {
    api.set(
      "PATCH /v1/oauth_providers/google",
      problem(400, "request.validation_failed", "The request is not valid.", {
        errors: [
          {
            in: "body",
            field: "client_secret",
            code: "required",
            detail: "Enter the client secret.",
          },
        ],
      }),
      { status: 200, body: savedGoogle },
    );
    await page.goto(methods);
    await hydrated(page);
    const google = region(page, "Google");
    await expect(google.getByText("Not set up")).toBeVisible();
    await expect(
      google.getByLabel("Callback URL", { exact: true }),
    ).toHaveValue("http://localhost:3100/auth/oauth/google/callback");
    await expect(
      google.getByLabel("Callback URL", { exact: true }),
    ).toHaveAttribute("readonly", "");
    await expect(
      google.getByRole("button", { name: "Copy Google callback URL" }),
    ).toBeVisible();
    await expect(
      google.getByRole("button", { name: "Remove Google" }),
    ).toHaveCount(0);

    await google
      .getByLabel("Client ID", { exact: true })
      .fill(" 123.apps.googleusercontent.com ");
    await google.getByRole("button", { name: "Save Google" }).click();
    await expect(google.getByText("Enter the client secret.")).toBeVisible();
    await expect(
      google.getByLabel("Client secret", { exact: true }),
    ).toBeFocused();
    await expect(
      google.getByLabel("Client secret", { exact: true }),
    ).toHaveAttribute("aria-invalid", "true");

    await google.getByLabel("Client secret", { exact: true }).fill("s3cret");
    await google
      .getByLabel("Native client IDs", { exact: true })
      .fill("ios.apps.googleusercontent.com\n\n");
    await google.getByRole("button", { name: "Save Google" }).click();
    await expect(google.getByRole("status").last()).toHaveText("Saved.");

    const sent = api.sent("PATCH /v1/oauth_providers/google");
    expect(sent[0]!.body).toEqual({
      client_id: "123.apps.googleusercontent.com",
    });
    expect(sent[1]!.body).toEqual({
      client_id: "123.apps.googleusercontent.com",
      client_secret: "s3cret",
      native_client_ids: ["ios.apps.googleusercontent.com"],
    });
    await expect(google.getByText("On", { exact: true })).toBeVisible();
    await expect(
      google.getByLabel("Client secret", { exact: true }),
    ).toHaveValue("");
    await expect(
      google.getByText(
        "A client secret is saved. It is never shown; enter a new one to replace it.",
      ),
    ).toBeVisible();
  });

  test("a saved provider changes only what changed, and Remove asks first", async ({
    page,
    api,
  }) => {
    api.set(
      "GET /v1/oauth_providers",
      { status: 200, body: pageOf([savedGoogle, savedApple]) },
      {
        status: 200,
        body: pageOf([savedGoogle, unconfiguredProvider("apple")]),
      },
    );
    api.set("PATCH /v1/oauth_providers/apple", {
      status: 200,
      body: { ...savedApple, enabled: true },
    });
    api.set("DELETE /v1/oauth_providers/apple", { status: 204 });
    await page.goto(methods);
    await hydrated(page);
    const apple = region(page, "Apple");
    await expect(apple.getByText("Off", { exact: true })).toBeVisible();
    await expect(apple.getByLabel("Services ID", { exact: true })).toHaveValue(
      "com.example.web",
    );
    await expect(apple.getByLabel("Team ID", { exact: true })).toHaveValue(
      "ABCDE12345",
    );
    await expect(apple.getByLabel("Private key", { exact: true })).toHaveValue(
      "",
    );

    await apple.getByRole("switch", { name: "Apple sign in is on" }).click();
    await apple.getByRole("button", { name: "Save Apple" }).click();
    await expect(apple.getByRole("status").last()).toHaveText("Saved.");
    expect(api.sent("PATCH /v1/oauth_providers/apple")[0]!.body).toEqual({
      enabled: true,
    });

    await apple.getByRole("button", { name: "Remove Apple" }).click();
    const dialog = page.getByRole("dialog", { name: "Remove Apple sign in?" });
    await dialog.getByRole("button", { name: "Remove Apple" }).click();
    await expect(apple.getByText("Not set up")).toBeVisible();
    expect(api.sent("DELETE /v1/oauth_providers/apple")).toHaveLength(1);
    await expect(
      apple.getByLabel("Services ID", { exact: true }),
    ).toBeFocused();
  });

  test("a viewer reads every value with the controls off", async ({
    page,
    api,
  }) => {
    api.set("GET /v1/account/session", {
      status: 200,
      body: { ...signedIn, role: "viewer" },
    });
    api.set("GET /v1/oauth_providers", {
      status: 200,
      body: pageOf([savedGoogle, unconfiguredProvider("apple")]),
    });
    await page.goto(methods);
    await hydrated(page);
    await expect(
      page.getByText(
        "You can read these settings. Developers and admins can change them.",
      ),
    ).toBeVisible();
    await expect(page.getByRole("switch", { name: "Passcode" })).toBeDisabled();
    await expect(
      region(page, "Email sign in").getByRole("button", { name: "Save" }),
    ).toBeDisabled();
    const google = region(page, "Google");
    await expect(google.getByLabel("Client ID", { exact: true })).toHaveValue(
      savedGoogle.client_id!,
    );
    await expect(
      google.getByLabel("Client ID", { exact: true }),
    ).toBeDisabled();
    await expect(
      google.getByRole("button", { name: "Remove Google" }),
    ).toBeDisabled();
    await expect(
      google.getByRole("button", { name: "Copy Google callback URL" }),
    ).toBeEnabled();
  });

  for (const colorScheme of ["light", "dark"] as const) {
    test(`passes axe in ${colorScheme}`, async ({ page, api }) => {
      api.set("GET /v1/oauth_providers", {
        status: 200,
        body: pageOf([savedGoogle, savedApple]),
      });
      await page.emulateMedia({ colorScheme });
      await page.goto(methods);
      await hydrated(page);
      await expect(region(page, "Apple")).toBeVisible();
      await axe(page);
    });
  }
});
