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
  test("is a plain page that lists where to start and every service", async ({
    page,
  }) => {
    await page.goto("/docs/");
    await expect(page.locator(".hero")).toHaveCount(0);
    const content = page.locator(".sl-markdown-content");
    await expect(
      content.getByRole("heading", { level: 2, name: "Start here" }),
    ).toBeVisible();
    const links: Array<[string, string]> = [
      ["Install on a server", "/docs/start/install/"],
      ["Build your first app", "/docs/start/first-app/"],
      ["Check your server", "/docs/start/check-your-server/"],
      ["Known gaps", "/docs/start/known-gaps/"],
      ["Auth", "/docs/start/password-sign-in/"],
      ["Database", "/docs/database/tables-and-migrations/"],
      ["Storage", "/docs/storage/buckets-files/"],
      ["Realtime", "/docs/realtime/"],
      ["Functions", "/docs/functions/runtimes-and-builds/"],
      ["Sites", "/docs/sites/static-sites/"],
      ["Email", "/docs/email/sending/"],
      ["Webhooks", "/docs/webhooks/"],
      ["Orvano on GitHub", "https://github.com/orvanohq/orvano"],
    ];
    for (const [name, href] of links) {
      await expect(
        content.getByRole("link", { name, exact: true }),
      ).toHaveAttribute("href", href);
    }
  });

  // The whole sidebar, group by group (spec 0099, AC-1). A new page goes here and in sidebar.mjs.
  const groups: Record<string, string[]> = {
    "Start here": [
      "Overview",
      "Build your first app",
      "Install on a server",
      "Install a release",
      "Coolify and Dokploy",
      "First run",
      "Setup check",
      "Known gaps",
      "Feedback and problems",
    ],
    Projects: [
      "Projects and platforms",
      "The project overview",
      "The command palette",
      "Members and roles",
      "API keys",
      "Audit log",
      "Logs",
    ],
    Auth: [
      "Email and password sign in",
      "Magic link and passcode sign in",
      "Google and Apple sign in",
      "Sessions and tokens",
      "Users and labels",
      "Abuse protection",
    ],
    Database: [
      "Databases",
      "Tables and migrations",
      "Permissions",
      "Rows",
      "Typed queries",
      "Transactions",
      "SQL console",
    ],
    Storage: [
      "Buckets and files",
      "File permissions and links",
      "Resumable uploads",
      "Transform images",
      "File columns",
      "S3 compatible storage",
      "Storage in the console",
    ],
    Realtime: [
      "Realtime events",
      "Realtime in TypeScript and React",
      "Realtime in Dart and Flutter",
      "Presence and broadcast",
      "Room rules",
      "Resume after reconnect",
      "Realtime in the console",
    ],
    Functions: [
      "Runtimes and builds",
      "Deployments and secrets",
      "Deploys from GitHub",
      "Calling functions",
      "Event and cron triggers",
      "Functions in the console",
    ],
    Sites: [
      "Static sites and deployments",
      "Next.js SSR sites",
      "Custom domains",
      "Deploys from GitHub",
      "Sites in the console",
    ],
    Email: [
      "Email",
      "Account emails",
      "Sending email",
      "Email topics",
      "Email templates",
      "Scheduling and the log",
    ],
    Webhooks: ["Webhooks"],
    "AI agents": [
      "MCP server",
      "Local MCP server",
      "MCP sign in with OAuth",
      "MCP resources and prompts",
      "Agent tokens",
      "Approvals",
      "Skills for coding agents",
      "Docs for agents",
      "The AI area",
    ],
    CLI: [
      "CLI quickstart",
      "Start a project",
      "Config as code",
      "Local dev stack",
      "Projects, keys and more",
      "Storage from the CLI",
      "Logs from the CLI",
      "CLI reference",
      "Command list",
    ],
    SDKs: ["TypeScript SDK", "Next.js", "Dart SDK", "Flutter SDK", "C# SDK"],
    Operate: [
      "Check your server",
      "Monitoring",
      "Settings",
      "The console's own address",
      "Backups and restore",
      "Upgrades",
      "Versions and compatibility",
      "Function sandbox",
      "Verify a release",
      "Security",
    ],
    Concepts: ["IDs", "Project isolation", "Events", "Secrets encryption"],
    API: [
      "API overview",
      "Errors",
      "Pagination",
      "Safe retries",
      "Dry runs",
      "Rate limits",
      "Contract",
      "Event list",
      "Reading the API reference",
    ],
  };
  const referenceGroups = ["Client API", "Server API", "Management API"];

  test("the sidebar lists every group and page in order, with the reference folded", async ({
    page,
  }) => {
    await page.goto("/docs/");
    const sidebar = page.locator(".sidebar-content");
    await expect(sidebar.locator(".group-label")).toHaveText([
      ...Object.keys(groups),
      ...referenceGroups,
    ]);
    // Links by role are the visible ones, so the folded groups' pages are not among them.
    await expect(sidebar.getByRole("link")).toHaveText(
      Object.values(groups).flat(),
    );
  });

  test("a reference group opens on a click, and is open on its own pages", async ({
    page,
  }) => {
    await page.goto("/docs/");
    const sidebar = page.locator(".sidebar-content");
    const sites = sidebar.getByRole("link", { name: "Sites and domains" });
    await expect(sites).toHaveCount(0);
    await sidebar.getByText("Management API", { exact: true }).click();
    await expect(sites).toBeVisible();

    await page.goto("/docs/api/reference/client/rows/");
    await expect(
      sidebar.getByRole("link", { name: "Rows", exact: true }).last(),
    ).toHaveAttribute("aria-current", "page");
  });
});

// Spec 0099, AC-4: each page links to itself as Markdown; the 404 page has no such twin.
test.describe("the View as Markdown link", () => {
  for (const [url, markdown] of [
    ["/docs/", "/docs.md"],
    ["/docs/realtime/", "/docs/realtime.md"],
    ["/docs/api/reference/client/rows/", "/docs/api/reference/client/rows.md"],
  ]) {
    test(`${url} links to ${markdown}`, async ({ page, request }) => {
      await page.goto(url);
      await expect(
        page.getByRole("link", { name: "View as Markdown" }),
      ).toHaveAttribute("href", markdown);
      expect((await request.get(markdown)).status()).toBe(200);
    });
  }

  test("the 404 page has none", async ({ page }) => {
    await page.goto("/no-such-page/");
    await expect(
      page.getByRole("link", { name: "View as Markdown" }),
    ).toHaveCount(0);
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

test.describe("the console address page (spec 0105, AC-18)", () => {
  test("says how to set it, take it out and get back in, and is in the Operate group", async ({
    page,
  }) => {
    await page.goto("/docs/operate/settings/");
    await page
      .locator(".sidebar-content")
      .getByRole("link", { name: "The console's own address", exact: true })
      .click();
    await expect(page).toHaveURL(/\/docs\/operate\/console-address\/$/);
    for (const name of [
      "What each address serves",
      "On a new server",
      "Add it to a running server",
      "Take it out again",
      "If you cannot open the console",
      "What it protects",
    ]) {
      await expect(
        page.getByRole("heading", { level: 2, name, exact: true }),
      ).toBeVisible();
    }
  });
});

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
