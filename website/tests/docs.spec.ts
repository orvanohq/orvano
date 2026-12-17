import { readFileSync } from "node:fs";
import path from "node:path";

import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Locator, type Page } from "@playwright/test";
import { parse } from "yaml";

import {
  colour,
  open,
  pages,
  radius,
  styles,
  themes,
  websiteRoot,
} from "./helpers";

// Spec 0004, "Tests". Each block names the acceptance criterion it locks.

test.describe("AC-12: accessibility", () => {
  for (const theme of themes) {
    for (const [name, url] of pages) {
      test(`axe finds no WCAG A or AA violation on ${name} in ${theme}`, async ({
        page,
      }) => {
        await open(page, url, theme);
        await expectNoAxeViolations(page);
      });
    }

    test(`axe finds no WCAG A or AA violation on the docs home at 375 by 812 in ${theme}`, async ({
      page,
    }) => {
      await page.setViewportSize({ width: 375, height: 812 });
      await open(page, "/docs/", theme);
      await expectNoAxeViolations(page);
    });
  }

  for (const theme of themes) {
    test(`the first sidebar link, the theme select and the site title show an unclipped 2px brand ring in ${theme}`, async ({
      page,
    }) => {
      await open(page, "/docs/start/check-your-server/", theme);
      const pane = page.locator(".sidebar-pane");
      for (const [target, clip] of [
        [page.locator("a.site-title"), null],
        [page.locator("header starlight-theme-select select"), null],
        [page.locator(".sidebar-content a").first(), pane],
      ] as const) {
        await tabTo(page, target);
        await expectRing(page, target, clip, theme);
      }
    });
  }
});

test.describe("AC-1: addresses", () => {
  test("/ lands on /docs/", async ({ page }) => {
    await page.goto("/");
    await expect(page).toHaveURL(/\/docs\/$/);
  });

  test("the sitemap lists every page under https://orvano.dev/docs/", () => {
    const sitemap = readFileSync(
      path.join(websiteRoot, "dist", "sitemap-0.xml"),
      "utf8",
    );
    expect(sitemap).toContain("<loc>https://orvano.dev/docs/</loc>");
    expect(sitemap).toContain(
      "<loc>https://orvano.dev/docs/start/check-your-server/</loc>",
    );
    expect(sitemap).toContain(
      "<loc>https://orvano.dev/docs/concepts/ids/</loc>",
    );
    expect(sitemap).toContain(
      "<loc>https://orvano.dev/docs/concepts/project-isolation/</loc>",
    );
    expect(sitemap).toContain(
      "<loc>https://orvano.dev/docs/concepts/events/</loc>",
    );
    expect(sitemap).toContain(
      "<loc>https://orvano.dev/docs/concepts/secrets-encryption/</loc>",
    );
    for (const slug of [
      "overview",
      "errors",
      "pagination",
      "idempotency",
      "dry-runs",
      "rate-limits",
      "contract",
    ]) {
      expect(sitemap).toContain(
        `<loc>https://orvano.dev/docs/api/${slug}/</loc>`,
      );
    }
    expect(sitemap).toContain("<loc>https://orvano.dev/docs/sdks/dart/</loc>");
    expect(sitemap).toContain(
      "<loc>https://orvano.dev/docs/sdks/csharp/</loc>",
    );
    expect(sitemap).toContain("<loc>https://orvano.dev/docs/realtime/</loc>");
    expect(sitemap).toContain(
      "<loc>https://orvano.dev/docs/realtime/resume/</loc>",
    );
    for (const sdk of ["typescript", "dart"]) {
      expect(sitemap).toContain(
        `<loc>https://orvano.dev/docs/realtime/${sdk}/</loc>`,
      );
    }
    expect(sitemap).toContain(
      "<loc>https://orvano.dev/docs/sdks/nextjs/</loc>",
    );
  });
});

test.describe("Spec 0007, AC-17: the errors page is generated from the contract", () => {
  test("every code in contract/errors.yaml has an anchor on /docs/api/errors/", async ({
    page,
  }) => {
    const file = readFileSync(
      path.join(websiteRoot, "../contract/errors.yaml"),
      "utf8",
    );
    const codes = (
      parse(file) as { errors: Array<{ code: string }> }
    ).errors.map((entry) => entry.code);
    expect(codes.length).toBeGreaterThan(0);

    await page.goto("/docs/api/errors/");
    for (const code of codes) {
      await expect(page.locator(`[id="${code}"]`)).toHaveCount(1);
    }
  });

  test("descriptions and default hints show code spans, never raw backticks", async ({
    page,
  }) => {
    await page.goto("/docs/api/errors/");
    const texts = await page
      .locator(".error-group p")
      .evaluateAll((nodes) => nodes.map((node) => node.textContent ?? ""));
    expect(texts.length).toBeGreaterThan(0);
    expect(texts.filter((text) => text.includes("`"))).toEqual([]);
    await expect(
      page.locator(".error-hint code", {
        hasText: "pnpm --filter @orvano/console build",
      }),
    ).toHaveCount(1);
  });
});

test.describe("AC-3: the look follows the tokens", () => {
  for (const theme of themes) {
    test(`colours, the title, the mark and the fonts in ${theme}`, async ({
      page,
    }) => {
      await open(page, "/docs/", theme);

      expect(
        await styles(page, "body", [
          "background-color",
          "color",
          "font-size",
          "font-family",
        ]),
      ).toMatchObject({
        "background-color": colour("bg", theme),
        color: colour("ink", theme),
      });
      const content = await styles(page, ".sl-markdown-content p", [
        "font-size",
        "font-family",
      ]);
      expect(content["font-size"]).toBe("16px");
      expect(content["font-family"]).toMatch(/^"IBM Plex Sans"/);

      expect(
        await styles(
          page,
          '.sl-markdown-content a[href="/docs/start/check-your-server/"]',
          ["color"],
        ),
      ).toEqual({ color: colour("brand", theme) });

      expect(
        await styles(page, "header.header", [
          "background-color",
          "border-bottom-color",
        ]),
      ).toEqual({
        "background-color": colour("surface", theme),
        "border-bottom-color": colour("border", theme),
      });
      expect(
        await styles(page, ".sidebar-pane", [
          "background-color",
          "border-inline-end-color",
        ]),
      ).toEqual({
        "background-color": colour("surface", theme),
        "border-inline-end-color": colour("border", theme),
      });
      expect(
        await styles(page, '.sidebar-content a[aria-current="page"]', [
          "background-color",
          "color",
        ]),
      ).toEqual({
        "background-color": colour("brand-subtle", theme),
        color: colour("brand-ink", theme),
      });

      const title = page.locator("a.site-title");
      await expect(title).toHaveAttribute("href", "/docs/");
      await expect(title).toHaveText("Orvano");
      expect(
        await styles(page, "a.site-title", ["color", "font-weight"]),
      ).toEqual({ color: colour("ink", theme), "font-weight": "600" });
      expect(
        await styles(page, "a.site-title .mark", [
          "width",
          "height",
          "background-color",
          "border-radius",
        ]),
      ).toEqual({
        width: "10px",
        height: "10px",
        "background-color": colour("brand", theme),
        "border-radius": radius("radius-sm"),
      });

      await page.goto("/docs/start/check-your-server/");
      const code = await styles(page, ".expressive-code .ec-line", [
        "font-size",
        "font-family",
      ]);
      expect(code["font-size"]).toBe("13px");
      expect(code["font-family"]).toMatch(/^"IBM Plex Mono"/);
    });
  }
});

test.describe("AC-4: the theme switch", () => {
  const bg = (page: Page) =>
    page.evaluate(() => getComputedStyle(document.body).backgroundColor);

  test("offers Auto, Dark and Light", async ({ page }) => {
    await page.goto("/docs/");
    await expect(
      page.locator("header starlight-theme-select select option"),
    ).toHaveText(["Dark", "Light", "Auto"]);
  });

  test("Auto follows the OS", async ({ page }) => {
    for (const theme of themes) {
      await page.emulateMedia({ colorScheme: theme });
      await page.goto("/docs/");
      expect(await bg(page)).toBe(colour("bg", theme));
    }
  });

  for (const [os, choice] of [
    ["dark", "light"],
    ["light", "dark"],
  ] as const) {
    test(`${choice} overrides an OS in ${os} mode and survives a reload`, async ({
      page,
    }) => {
      await page.emulateMedia({ colorScheme: os });
      await page.goto("/docs/");
      expect(await bg(page)).toBe(colour("bg", os));
      await page
        .locator("header starlight-theme-select select")
        .selectOption(choice);
      expect(await bg(page)).toBe(colour("bg", choice));
      await page.reload();
      expect(await bg(page)).toBe(colour("bg", choice));
    });
  }

  for (const os of themes) {
    test(`with JavaScript off, the site is dark on an OS in ${os} mode`, async ({
      browser,
    }) => {
      // Starlight writes data-theme="dark" into the built HTML (spec 0004, AC-4).
      const context = await browser.newContext({
        javaScriptEnabled: false,
        colorScheme: os,
      });
      const page = await context.newPage();
      await page.goto("/docs/");
      expect(await bg(page)).toBe(colour("bg", "dark"));
      await context.close();
    });
  }
});

test.describe("AC-5: fonts come from the site itself", () => {
  for (const [name, url] of pages) {
    test(`${name} makes no request to another origin`, async ({
      page,
      baseURL,
    }) => {
      const origin = new URL(baseURL ?? "").origin;
      const requests: string[] = [];
      page.on("request", (request) => requests.push(request.url()));
      await page.goto(url);
      await page.waitForLoadState("networkidle");
      await page.evaluate(() => document.fonts.ready);

      expect(
        requests.filter(
          (r) => !r.startsWith("data:") && new URL(r).origin !== origin,
        ),
      ).toEqual([]);
      expect(requests.some((r) => /ibm-plex-sans.*\.woff2$/.test(r))).toBe(
        true,
      );
      expect(
        await page.evaluate(() => [
          document.fonts.check('400 16px "IBM Plex Sans"'),
          document.fonts.check('600 16px "IBM Plex Sans"'),
        ]),
      ).toEqual([true, true]);
    });
  }
});

test.describe("AC-6: the docs home", () => {
  test("is a plain page with the pre alpha note and a Start here list", async ({
    page,
  }) => {
    await page.goto("/docs/");
    await expect(page.locator(".hero")).toHaveCount(0);
    await expect(page.locator(".starlight-aside--note")).toContainText(
      "Orvano is pre alpha. These docs grow with each release.",
    );
    const content = page.locator(".sl-markdown-content");
    await expect(
      content.getByRole("heading", { level: 2, name: "Start here" }),
    ).toBeVisible();
    await expect(
      content.getByRole("link", { name: "Check your server" }),
    ).toHaveAttribute("href", "/docs/start/check-your-server/");
    await expect(
      content.getByRole("link", { name: "Known gaps in the alpha" }),
    ).toHaveAttribute("href", "/docs/start/known-gaps/");
    await expect(
      content.getByRole("link", { name: "Orvano on GitHub" }),
    ).toHaveAttribute("href", "https://github.com/orvanohq/orvano");
  });

  // Spec 0004 shipped one group; spec 0005 adds Concepts after it; spec 0006 adds API last; spec 0007 adds Contract to API;
  // spec 0008 adds Events to Concepts; spec 0009 adds Secrets encryption to Concepts; spec 0010 adds First run;
  // spec 0011 adds Members and roles; spec 0012 adds Projects and platforms; spec 0013 adds API keys; spec 0014
  // adds Audit log; spec 0016 adds Sessions and tokens after API keys; spec 0017 adds Email after Audit log;
  // spec 0018 adds Email and password sign in after Sessions and tokens; spec 0019 adds SDKs, with TypeScript SDK, last;
  // spec 0020 adds Dart SDK after it; spec 0021 adds Magic link and passcode sign in after Email and password sign in;
  // spec 0023 adds Next.js after TypeScript SDK; spec 0024 adds Account emails after Email; spec 0022 adds Google and Apple
  // sign in after Magic link and passcode sign in; spec 0025 adds Flutter SDK after Dart SDK; spec 0026 adds Abuse
  // protection after Google and Apple sign in; spec 0029 adds Install a release after Overview; spec 0028 adds Database,
  // with Tables and migrations, after Start here; spec 0027 adds Users and labels after Google and Apple sign in;
  // spec 0030 adds Permissions after Tables and migrations; spec 0031 adds CLI, with CLI quickstart and CLI reference, after Database;
  // spec 0035 adds MCP server after Agent tokens; spec 0040 adds Known gaps in the alpha after Install a release;
  // spec 0041 adds Storage, with Buckets and files, after Database.
  // spec 0042 adds Realtime, with Realtime events, after Database; spec 0044 adds Presence and broadcast and Room rules; spec 0046 adds Resume after reconnect; spec 0048 adds the two SDK pages after Realtime events; spec 0050 adds Realtime in the console after Resume after reconnect.
  // spec 0043 adds File permissions and links after Buckets and files.
  // spec 0045 adds Resumable uploads after File permissions and links, and spec 0047 S3 compatible storage after it.
  // spec 0049 adds Transform images after Resumable uploads.
  // spec 0051 adds File columns after Transform images.
  // spec 0052 adds Storage in the console after S3 compatible storage.
  // spec 0053 adds Function sandbox after Check your server.
  // spec 0054 adds Sending email and Email topics after Account emails; spec 0056 adds Email templates and Scheduling
  // and the log after them.
  // spec 0055 adds Functions, with Runtimes and builds, after Realtime.
  // spec 0060 adds Deployments and secrets after Runtimes and builds.
  // spec 0062 adds Calling functions after Deployments and secrets.
  // spec 0064 adds Event and cron triggers after Calling functions.
  // spec 0068 adds Functions in the console after Event and cron triggers.
  // spec 0066 adds Deploys from GitHub after Deployments and secrets.
  // spec 0057 adds Webhooks, with its one page, after Realtime.
  // spec 0059 adds Local dev stack between CLI quickstart and CLI reference; spec 0070 adds Projects, keys and more, Storage
  // from the CLI and Logs from the CLI before CLI reference, and the generated Command list after it.
  // spec 0061 adds Approvals after MCP server.
  // spec 0063 adds MCP sign in with OAuth between MCP server and Approvals.
  // spec 0080 adds The AI area after Approvals.
  // spec 0069 adds MCP resources and prompts after MCP sign in with OAuth.
  // spec 0072 adds Local MCP server after MCP resources and prompts.
  // spec 0078 adds Skills for coding agents after Local MCP server.
  // spec 0085 adds Docs for agents after Skills for coding agents.
  // spec 0065 adds Logs after Audit log.
  // spec 0073 adds C# SDK after Flutter SDK.
  // spec 0076 adds Sites, with Static sites and deployments, between Functions and Webhooks.
  // spec 0082 adds Next.js SSR sites after Static sites and deployments, then spec 0083 Custom domains.
  // spec 0087 adds the sites Deploys from GitHub after Custom domains; spec 0090 adds Sites in the console after it.
  // spec 0079 adds Start a project after CLI quickstart.
  // spec 0084 adds The project overview after Projects and platforms; spec 0088 adds The command palette after it.
  // spec 0089 adds Install on a server before Install a release, and Coolify and Dokploy after it.
  // spec 0093 adds Monitoring after Check your server; spec 0092 adds the Operate group with Backups and restore.
  // spec 0094 adds Databases at the head of Database.
  // spec 0095 adds Upgrades after Backups and restore; spec 0096 adds Verify a release after Upgrades; spec 0097 adds Security after it.
  test("the sidebar starts with Start here, holding Overview, Install on a server, Install a release, Coolify and Dokploy, Known gaps in the alpha, Check your server, Monitoring, Function sandbox, First run, Setup check, Members and roles, Projects and platforms, The project overview, The command palette, API keys, Agent tokens, MCP server, MCP sign in with OAuth, MCP resources and prompts, Local MCP server, Skills for coding agents, Docs for agents, Approvals, The AI area, Sessions and tokens, Email and password sign in, Magic link and passcode sign in, Google and Apple sign in, Users and labels, Abuse protection, Audit log, Logs, Email, Account emails, Sending email, Email topics, Email templates and Scheduling and the log, then Operate (Backups and restore, Upgrades, Verify a release, Security), then Database (Databases first), then Storage, then Realtime, then Functions, then Sites, then Webhooks, then CLI (quickstart, start a project, config as code, local dev stack, projects and keys, storage, logs, reference, command list), then Concepts, then API, then SDKs", async ({
    page,
  }) => {
    await page.goto("/docs/");
    const sidebar = page.locator(".sidebar-content");
    await expect(sidebar.locator(".group-label")).toHaveText([
      "Start here",
      "Operate",
      "Database",
      "Storage",
      "Realtime",
      "Functions",
      "Sites",
      "Webhooks",
      "CLI",
      "Concepts",
      "API",
      "SDKs",
    ]);
    await expect(sidebar.getByRole("link")).toHaveText([
      "Overview",
      "Install on a server",
      "Install a release",
      "Coolify and Dokploy",
      "Known gaps in the alpha",
      "Check your server",
      "Monitoring",
      "Function sandbox",
      "First run",
      "Setup check",
      "Members and roles",
      "Projects and platforms",
      "The project overview",
      "The command palette",
      "API keys",
      "Agent tokens",
      "MCP server",
      "MCP sign in with OAuth",
      "MCP resources and prompts",
      "Local MCP server",
      "Skills for coding agents",
      "Docs for agents",
      "Approvals",
      "The AI area",
      "Sessions and tokens",
      "Email and password sign in",
      "Magic link and passcode sign in",
      "Google and Apple sign in",
      "Users and labels",
      "Abuse protection",
      "Audit log",
      "Logs",
      "Email",
      "Account emails",
      "Sending email",
      "Email topics",
      "Email templates",
      "Scheduling and the log",
      "Backups and restore",
      "Upgrades",
      "Verify a release",
      "Security",
      "Databases",
      "Tables and migrations",
      "Permissions",
      "SQL console",
      "Rows",
      "Transactions",
      "Typed queries",
      "Buckets and files",
      "File permissions and links",
      "Resumable uploads",
      "Transform images",
      "File columns",
      "S3 compatible storage",
      "Storage in the console",
      "Realtime events",
      "Realtime in TypeScript and React",
      "Realtime in Dart and Flutter",
      "Presence and broadcast",
      "Room rules",
      "Resume after reconnect",
      "Realtime in the console",
      "Runtimes and builds",
      "Deployments and secrets",
      "Deploys from GitHub",
      "Calling functions",
      "Event and cron triggers",
      "Functions in the console",
      "Static sites and deployments",
      "Next.js SSR sites",
      "Custom domains",
      "Deploys from GitHub",
      "Sites in the console",
      "Webhooks",
      "CLI quickstart",
      "Start a project",
      "Config as code",
      "Local dev stack",
      "Projects, keys and more",
      "Storage from the CLI",
      "Logs from the CLI",
      "CLI reference",
      "Command list",
      "IDs",
      "Project isolation",
      "Events",
      "Secrets encryption",
      "API overview",
      "Errors",
      "Pagination",
      "Safe retries",
      "Dry runs",
      "Rate limits",
      "Contract",
      "TypeScript SDK",
      "Next.js",
      "Dart SDK",
      "Flutter SDK",
      "C# SDK",
    ]);
  });
});

// Spec 0075, AC-4: the site serves the orvano.json schema, the same bytes as the committed contract file.
test.describe("the orvano.json schema", () => {
  test("is served at /schema/orvano.json as the contract file, word for word", async ({
    request,
  }) => {
    const answer = await request.get("/schema/orvano.json");
    expect(answer.status()).toBe(200);
    expect(await answer.text()).toBe(
      readFileSync(
        path.join(websiteRoot, "..", "contract", "orvano.schema.json"),
        "utf8",
      ),
    );
  });
});

test.describe("AC-7: the sample page", () => {
  test("shows check-health.ts word for word, titled, as TypeScript", async ({
    page,
  }) => {
    await page.goto("/docs/start/check-your-server/");
    const block = page.locator(".expressive-code", {
      has: page.locator("figcaption", { hasText: "check-health.ts" }),
    });
    await expect(block).toHaveCount(1);
    await expect(block.locator("figcaption .title")).toHaveText(
      "check-health.ts",
    );
    await expect(block.locator("pre")).toHaveAttribute("data-language", "ts");

    // An empty line holds a lone line break so it keeps its height; it reads as "".
    const lines = (await block.locator(".ec-line").allTextContents()).map(
      (line) => line.replace(/\n$/, ""),
    );
    const file = readFileSync(
      path.join(websiteRoot, "samples", "typescript", "check-health.ts"),
      "utf8",
    );
    expect(lines.join("\n")).toBe(file.replace(/\n$/, ""));
  });
});

test.describe("AC-11: code blocks", () => {
  for (const theme of themes) {
    test(`the editor, the title tab and the terminal frame sit on surface-subtle in ${theme}`, async ({
      page,
    }) => {
      await open(page, "/docs/start/check-your-server/", theme);
      const subtle = colour("surface-subtle", theme);
      const border = colour("border", theme);

      expect(await styles(page, ".expressive-code", ["--ec-brdRad"])).toEqual({
        "--ec-brdRad": radius("radius-md"),
      });
      expect(
        await styles(page, ".expressive-code figure.frame", ["box-shadow"]),
      ).toEqual({ "box-shadow": "none" });

      expect(
        await styles(page, "figure.frame.has-title pre", [
          "background-color",
          "border-left-color",
          "border-right-color",
          "border-bottom-color",
        ]),
      ).toEqual({
        "background-color": subtle,
        "border-left-color": border,
        "border-right-color": border,
        "border-bottom-color": border,
      });
      expect(
        await styles(page, "figure.frame.has-title figcaption .title", [
          "background-color",
        ]),
      ).toEqual({ "background-color": subtle });
      expect(
        await styles(page, "figure.frame.is-terminal figcaption", [
          "background-color",
          "border-left-color",
        ]),
      ).toEqual({ "background-color": subtle, "border-left-color": border });
      expect(
        await styles(page, "figure.frame.is-terminal pre", [
          "background-color",
        ]),
      ).toEqual({ "background-color": subtle });
    });
  }
});

async function expectNoAxeViolations(page: Page) {
  // Expressive Code makes a code block that scrolls focusable from a debounced script; wait for it.
  await page.waitForFunction(() =>
    [...document.querySelectorAll(".expressive-code pre")].every(
      (pre) =>
        pre.scrollWidth <= pre.clientWidth || pre.hasAttribute("tabindex"),
    ),
  );
  const results = await new AxeBuilder({ page })
    .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"])
    .analyze();
  expect(
    results.violations.map((v) => ({
      id: v.id,
      nodes: v.nodes.map((n) => n.target),
    })),
  ).toEqual([]);
}

async function tabTo(page: Page, target: Locator) {
  for (let i = 0; i < 40; i++) {
    await page.keyboard.press("Tab");
    if (await target.evaluate((node) => node === document.activeElement)) {
      return;
    }
  }
  throw new Error("Tab never reached the element.");
}

/** The ring is a 2px solid brand outline, and its outer edge sits inside the viewport and any clipping pane. */
async function expectRing(
  page: Page,
  target: Locator,
  clip: Locator | null,
  theme: "light" | "dark",
) {
  const ring = await target.evaluate((node) => {
    const style = getComputedStyle(node);
    const box = node.getBoundingClientRect();
    const reach =
      parseFloat(style.outlineOffset) + parseFloat(style.outlineWidth);
    return {
      width: style.outlineWidth,
      style: style.outlineStyle,
      color: style.outlineColor,
      left: box.left - reach,
      top: box.top - reach,
      right: box.right + reach,
      bottom: box.bottom + reach,
    };
  });
  expect(ring).toMatchObject({
    width: "2px",
    style: "solid",
    color: colour("brand", theme),
  });

  const viewport = page.viewportSize() ?? { width: 0, height: 0 };
  const bounds = clip
    ? await clip.evaluate((node) => {
        const box = node.getBoundingClientRect();
        return {
          left: box.left + node.clientLeft,
          top: box.top + node.clientTop,
          right: box.left + node.clientLeft + node.clientWidth,
          bottom: box.top + node.clientTop + node.clientHeight,
        };
      })
    : { left: 0, top: 0, right: viewport.width, bottom: viewport.height };
  expect(ring.left).toBeGreaterThanOrEqual(bounds.left);
  expect(ring.top).toBeGreaterThanOrEqual(bounds.top);
  expect(ring.right).toBeLessThanOrEqual(bounds.right);
  expect(ring.bottom).toBeLessThanOrEqual(bounds.bottom);
}

// Spec 0088, AC-20: the command palette page lists every action of the console's catalog, with its lowest role.
test.describe("the security page (spec 0097, AC-7)", () => {
  test("has its heading, links SECURITY.md and the threat model, and is in the Operate group", async ({
    page,
  }) => {
    await page.goto("/docs/operate/security/");
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(
      "Security",
    );
    await expect(
      page.locator(
        'main a[href="https://github.com/orvanohq/orvano/blob/main/SECURITY.md"]',
      ),
    ).toHaveText("SECURITY.md");
    await expect(
      page.locator(
        'main a[href="https://github.com/orvanohq/orvano/blob/main/docs/security/threat-model.md"]',
      ),
    ).toBeVisible();
    await expect(
      page.getByRole("heading", { level: 2, name: "What stays your job" }),
    ).toBeVisible();

    await page.goto("/docs/operate/upgrades/");
    await page
      .locator(".sidebar-content")
      .getByRole("link", { name: "Security", exact: true })
      .click();
    await expect(page).toHaveURL(/\/docs\/operate\/security\/$/);
  });
});

test.describe("the command palette page", () => {
  test("lists every palette action with its lowest role", async ({ page }) => {
    const source = readFileSync(
      path.join(websiteRoot, "..", "console", "src", "palette", "actions.ts"),
      "utf8",
    );
    const actions = [
      ...source.matchAll(
        /\n {2}"[a-z_.]+": action\(\{[^}]*?text: "([^"]+)",[^}]*?minRole: "(\w+)"/g,
      ),
    ].map(([, text, role]) => ({ text: text!, role: role! }));
    expect(actions.length).toBeGreaterThan(30);

    await page.goto("/docs/start/command-palette/");
    const rows = page.locator("table").filter({ hasText: "Lowest role" });
    for (const { text, role } of actions) {
      const row = rows.getByRole("row").filter({
        has: page.getByRole("cell", { name: text, exact: true }),
      });
      await expect(row, `${text} is on the page`).toHaveCount(1);
      await expect(row.getByRole("cell").nth(1)).toHaveText(role);
    }
  });
});

// Spec 0091, AC-19 and AC-24: every console "How to fix" link lands on a section, and every reason has a row.
test.describe("setup check page", () => {
  test("has a section per check and a row per reason", async ({ page }) => {
    const source = readFileSync(
      path.join(
        websiteRoot,
        "..",
        "docs",
        "specs",
        "0091-setup-check",
        "index.md",
      ),
      "utf8",
    );
    const table = source.slice(
      source.indexOf("| Check | `passed` |"),
      source.indexOf("**Details**"),
    );
    const rows = [...table.matchAll(/^\| `([a-z_]+)` \|(.+)$/gm)];
    expect(rows).toHaveLength(8);

    await page.goto("/docs/start/setup-check/");
    for (const [, id, rest] of rows) {
      const section = page.locator(`h2#${id!.replaceAll("_", "-")}`);
      await expect(section, `${id} has its section`).toHaveCount(1);
      const reasons = [...rest!.matchAll(/`([a-z_]+)`/g)].map(([, r]) => r!);
      const sectionTable = page.locator(
        `xpath=(//h2[@id="${id!.replaceAll("_", "-")}"]/following::table)[1]`,
      );
      for (const reason of reasons) {
        await expect(
          sectionTable.getByRole("cell", { name: reason, exact: true }),
          `${id} explains ${reason}`,
        ).toHaveCount(1);
      }
    }
  });
});
