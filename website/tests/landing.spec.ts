import { existsSync, readFileSync } from "node:fs";
import path from "node:path";

import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page } from "@playwright/test";

import {
  description,
  needs,
  services,
  session,
  socialCard,
  tagline,
  title,
} from "../src/landing/content";
import { colour, open, styles, themes, websiteRoot } from "./helpers";

// Spec 0100. Each block names the acceptance criterion it locks.

const dist = path.join(websiteRoot, "dist");
const read = (file: string) => readFileSync(path.join(dist, file), "utf8");

/** The release the texts name; the first beta turns them (spec 0102). */
const namedRelease = readFileSync(
  path.join(websiteRoot, "../.github/docs-version"),
  "utf8",
).trim();

/** A docs page as Markdown, from the build (spec 0085). */
const docsPage = (id: string) => read(`docs/${id}.md`);

/** A docs page's words as a reader sees them: no code marks, bold or link targets, and straight quotes. */
const docsWords = (id: string) =>
  docsPage(id)
    .replace(/[`*]/g, "")
    .replace(/\]\([^)]*\)/g, "]")
    .replace(/[[\]]/g, "")
    .replace(/’/g, "'");

/** Every fenced block of a Markdown text, without its fence lines. */
function blocks(markdown: string): string[] {
  return [...markdown.matchAll(/^```[^\n]*\n([\s\S]*?)\n```$/gm)].map(
    (match) => match[1],
  );
}

/** The landing page's commands: the docs page each one names, its label and its text. */
async function commands(page: Page) {
  return page.locator("[data-command]").evaluateAll((nodes) =>
    nodes.map((node) => ({
      source: (node as HTMLElement).dataset.command ?? "",
      target: node.querySelector(".command-bar span")?.textContent ?? "",
      code: node.querySelector("code")?.textContent ?? "",
    })),
  );
}

test.describe("AC-1: the page at /", () => {
  test("answers 200 at / with its sections in order", async ({ page }) => {
    const response = await page.goto("/");
    expect(response?.status()).toBe(200);
    expect(response?.request().redirectedFrom()).toBeNull();
    await expect(page).toHaveURL(/:\d+\/$/);
    await expect(page.locator("h1")).toHaveText(tagline);
    await expect(page.locator("h2")).toHaveText([
      "What your app gets",
      "Install it on your server",
      "Connect your coding agent",
    ]);

    const levels = await page
      .locator("h1, h2, h3, h4, h5, h6")
      .evaluateAll((nodes) => nodes.map((node) => Number(node.tagName[1])));
    expect(levels[0]).toBe(1);
    expect(levels.filter((level) => level === 1)).toHaveLength(1);
    levels.slice(1).forEach((level, index) => {
      expect(level - levels[index]).toBeLessThanOrEqual(1);
    });
  });
});

test.describe("AC-2 and AC-5: what it says is true", () => {
  test("shows the eight services, each linked", async ({ page }) => {
    await page.goto("/");
    const items = page.locator(".services li");
    await expect(items).toHaveCount(8);
    for (const [index, service] of services.entries()) {
      const item = items.nth(index);
      await expect(item.getByRole("link")).toHaveText(service.name);
      await expect(item.getByRole("link")).toHaveAttribute(
        "href",
        service.href,
      );
      await expect(item).toContainText(service.text);
    }
  });

  // The words each service sentence rests on, and the docs pages that hold them (spec 0100, "Backed by").
  const backing: Record<string, Array<[page: string, words: string[]]>> = {
    Database: [
      ["database/permissions", ["row level security"]],
      ["database/tables-and-migrations", ["you plan, read and then apply"]],
    ],
    Auth: [
      ["start/password-sign-in", ["email and a password"]],
      ["start/passwordless-sign-in", ["magic link", "six digit code"]],
      ["start/google-and-apple-sign-in", ["Google", "Apple"]],
    ],
    Storage: [
      ["storage/permissions", ["signed links"]],
      ["storage/resumable-uploads", ["dropped connection"]],
      ["storage/transforms", ["resized"]],
    ],
    Realtime: [
      ["realtime", ["same read rules as the REST API"]],
      ["realtime/presence-broadcast", ["presence", "broadcast"]],
    ],
    Functions: [
      ["functions/runtimes-and-builds", ["Node.js 22", "Dart 3", ".NET 10"]],
      ["functions/calling-functions", ["own URL"]],
      ["functions/triggers", ["on a schedule"]],
    ],
    Sites: [
      ["sites/static-sites", ["preview address", "rollback"]],
      ["sites/nextjs", ["Next.js"]],
      ["sites/custom-domains", ["your own domain"]],
    ],
    Email: [
      ["email/sending", ["your own SMTP server"]],
      ["email/templates", ["a template is an email your project keeps"]],
      ["email/topics", ["a topic is a list your users can be on"]],
      ["email/scheduling", ["30 days ahead"]],
    ],
    Webhooks: [
      [
        "webhooks",
        [
          "signed in the Standard Webhooks format",
          "retried for 24 hours",
          "with a delivery log, replay",
        ],
      ],
    ],
  };

  test("every service is backed by its docs pages", () => {
    expect(Object.keys(backing)).toEqual(services.map(({ name }) => name));
    for (const pages of Object.values(backing)) {
      for (const [id, words] of pages) {
        const text = docsWords(id).toLowerCase();
        for (const word of words) {
          expect(text, `"${word}" on docs/${id}`).toContain(word.toLowerCase());
        }
      }
    }
  });

  test("the example session is labelled and names real tools", async ({
    page,
  }) => {
    await page.goto("/");
    await expect(page.locator(".session caption")).toHaveText(/^Example: /);
    await expect(page.locator(".session tbody tr")).toHaveCount(session.length);
    const tools = docsPage("start/mcp");
    for (const { tool } of session) expect(tools).toContain(`\`${tool}\``);
  });

  test("what an agent may do is what the docs say", async ({ page }) => {
    // Each rule on the page, and the words on the docs pages it rests on.
    const rules: Array<[rule: string, backing: Array<[string, string]>]> = [
      [
        "It works in one project, with the scopes you pick, until its token expires or you revoke it.",
        [
          ["start/agent-tokens", "for one project, with only the scopes"],
          ["start/agent-tokens", "there is no token that never expires"],
          ["start/agent-tokens", "revoke it whenever you like"],
        ],
      ],
      [
        "A migration that drops a table or a column waits for your approval. So does deleting a database, a bucket, a function or a site.",
        [
          ["start/approvals", "drops a table or a column"],
          [
            "start/approvals",
            "never deletes a database, a bucket, a function or a site itself",
          ],
          ["start/mcp", "request_database_delete"],
        ],
      ],
      [
        "What it changes itself is in the audit log under its name. A change you approve runs as you and is logged under yours.",
        [
          [
            "start/agent-tokens",
            "Everything the agent changes shows up in the audit log under the agent's name",
          ],
          ["start/approvals", "its audit row name you, not the agent"],
        ],
      ],
    ];
    await page.goto("/");
    await expect(page.locator("#agents .rules li")).toHaveText(
      rules.map(([rule]) => rule),
    );
    for (const [, backing] of rules) {
      for (const [id, words] of backing) {
        expect(docsWords(id), `docs/${id}`).toContain(words);
      }
    }
  });

  test("where the data lives is what the storage page says", async ({
    page,
  }) => {
    await page.goto("/");
    await expect(page.locator(".intro").first()).toContainText(
      "Your tables and users live in PostgreSQL, and files on your server's disk or in an S3 compatible bucket.",
    );
    const storage = docsWords("storage/s3");
    expect(storage).toContain("keeps file bytes on your server's disk");
    expect(storage).toContain("in an S3 compatible bucket instead");
  });

  // Two states and nothing between them (spec 0102, AC-17): .github/scripts/beta-texts.py turns both pages at once.
  test("says whether the beta is out, and so does the install page", async ({
    page,
  }) => {
    await page.goto("/");
    const note = page.locator("#install [data-not-live]");
    const install = docsWords("start/install");
    const notLive = "Until get.orvano.dev is live";
    if (/-alpha\./.test(namedRelease)) {
      await expect(page.locator(".status")).toHaveText(
        /Pre alpha\s+The public beta is not out yet\./,
      );
      await expect(note).toContainText("This command does not work yet.");
      expect(install).toContain(notLive);
    } else {
      await expect(page.locator(".status")).toHaveText(
        /Public beta\s+Ready to try\. A release may still change the API\./,
      );
      await expect(note).toHaveCount(0);
      expect(install).not.toContain(notLive);
    }
  });
});

test.describe("AC-3, AC-4 and AC-7: commands match the docs", () => {
  test("every command is a code block of the docs page it names", async ({
    page,
  }) => {
    await page.goto("/");
    const shown = await commands(page);
    expect(shown.map(({ source }) => source)).toEqual([
      "docs/start/install",
      "docs/start/mcp-oauth",
      "docs/start/mcp-oauth",
      "docs/start/mcp-oauth",
    ]);
    for (const { source, target, code } of shown) {
      const markdown = read(`${source}.md`);
      expect(blocks(markdown), `${target} on ${source}`).toContain(code);
      if (target !== "Terminal") expect(markdown).toContain(`\`${target}\``);
    }
  });

  test("each setup ends with the docs page's own next step", async ({
    page,
  }) => {
    await page.goto("/");
    const setups = page.locator("#agents details");
    await expect(setups.locator("h3")).toHaveText([
      "Claude Code",
      "Cursor",
      "VS Code",
    ]);
    await expect(setups.first()).toHaveAttribute("open");
    const words = docsWords("start/mcp-oauth");
    const steps = await setups.locator("> p").allTextContents();
    expect(steps).toHaveLength(3);
    for (const step of steps) expect(words).toContain(step.trim());
    for (const href of [
      "/docs/start/mcp/",
      "/docs/start/local-mcp/",
      "/docs/start/approvals/",
      "/llms.txt",
    ]) {
      await expect(page.locator(`#agents a[href="${href}"]`)).toHaveCount(1);
    }
  });

  test("the install command is the first block of the install page", async ({
    page,
  }) => {
    await page.goto("/");
    const [install] = await commands(page);
    expect(install.code).toBe(blocks(docsPage("start/install"))[0]);
  });

  test("the server needs are the install page's", async ({ page }) => {
    // Each row is made of phrases that stand in one bullet of the install page, with only these words between them.
    const phrases: Record<string, string[]> = {
      Server: ["2 vCPUs, 4 GB of memory and 10 GB of free disk"],
      System: ["Ubuntu 24.04 or Debian 12"],
      Ports: ["80 and 443", "open to the internet"],
      Address: ["A domain", "localhost to try it out"],
    };
    const bullets = docsWords("start/install")
      .split("\n")
      .filter((line) => line.startsWith(" "));
    await page.goto("/");
    await expect(page.locator(".needs dt")).toHaveText(Object.keys(phrases));
    await expect(page.locator(".needs dd")).toHaveText(
      needs.map(({ text }) => text),
    );
    const shown = await page.locator(".needs dd").allTextContents();
    for (const [index, parts] of Object.values(phrases).entries()) {
      let rest = shown[index];
      for (const part of parts) {
        expect(rest).toContain(part);
        rest = rest.replace(part, "");
      }
      expect(rest.replace(/,|\bor\b|\s/g, "")).toBe("");
      expect(
        bullets.filter((line) =>
          parts.every((part) => new RegExp(`\\b${part}\\b`).test(line)),
        ),
        parts.join(" + "),
      ).toHaveLength(1);
    }
  });

  test("both pages agree on whether the install command is live", async ({
    page,
  }) => {
    await page.goto("/");
    const docsSayNotLive = docsPage("start/install").includes(
      "Until `get.orvano.dev` is live",
    );
    await expect(page.locator("[data-not-live]")).toHaveCount(
      docsSayNotLive ? 1 : 0,
    );
  });
});

test.describe("AC-8: links", () => {
  test("every link that stays on the site has a page and an anchor", async ({
    page,
  }) => {
    await page.goto("/");
    const hrefs = await page
      .locator("a[href]")
      .evaluateAll((nodes) =>
        nodes.map((node) => node.getAttribute("href") ?? ""),
      );
    expect(hrefs.length).toBeGreaterThan(20);
    for (const href of new Set(hrefs)) {
      if (href.startsWith("https://")) {
        expect(href).toMatch(/^https:\/\/github\.com\/orvanohq\/orvano(#|$)/);
        continue;
      }
      const url = new URL(href, "https://orvano.dev/");
      const file = url.pathname.endsWith("/")
        ? `${url.pathname}index.html`
        : url.pathname;
      expect(existsSync(path.join(dist, file)), href).toBe(true);
      if (url.hash) expect(read(file)).toContain(`id="${url.hash.slice(1)}"`);
    }
  });

  test("the README has the section the page sends people to", () => {
    expect(
      readFileSync(path.join(websiteRoot, "../README.md"), "utf8"),
    ).toContain("\n## Try it from source\n");
  });
});

test.describe("AC-9: the look follows the tokens", () => {
  for (const theme of themes) {
    test(`ground, text, fonts and the one primary button in ${theme}`, async ({
      page,
    }) => {
      await open(page, "/", theme);
      expect(await styles(page, "body", ["background-color", "color"])).toEqual(
        {
          "background-color": colour("bg", theme),
          color: colour("ink", theme),
        },
      );
      await expect(page.locator(".button.primary")).toHaveCount(1);
      expect(
        await styles(page, ".button.primary", ["background-color", "color"]),
      ).toEqual({
        "background-color": colour("brand", theme),
        color: colour("on-brand", theme),
      });
      const brandFills = await page
        .locator("body *")
        .evaluateAll(
          (nodes, brand) =>
            nodes
              .filter(
                (node) => getComputedStyle(node).backgroundColor === brand,
              )
              .map((node) => node.className),
          colour("brand", theme),
        );
      expect(brandFills).toEqual(["mark", "button primary"]);
      expect(
        (await styles(page, "h1", ["font-family"]))["font-family"],
      ).toMatch(/^"IBM Plex Sans"/);
      expect(
        (await styles(page, ".command code", ["font-family"]))["font-family"],
      ).toMatch(/^"IBM Plex Mono"/);
    });
  }
});

test.describe("AC-10: themes", () => {
  const theme = (page: Page) =>
    page.evaluate(() => document.documentElement.dataset.theme);
  const select = (page: Page) =>
    page.getByRole("combobox", { name: "Select theme" });

  test("Auto follows the OS, also while the page is open", async ({ page }) => {
    await page.emulateMedia({ colorScheme: "light" });
    await page.goto("/");
    await expect(select(page)).toHaveValue("auto");
    expect(await theme(page)).toBe("light");
    await page.emulateMedia({ colorScheme: "dark" });
    await expect.poll(() => theme(page)).toBe("dark");
  });

  test("a choice here holds in the docs, and the other way round", async ({
    page,
  }) => {
    await page.emulateMedia({ colorScheme: "dark" });
    await page.goto("/");
    await select(page).selectOption("light");
    expect(await theme(page)).toBe("light");

    await page.goto("/docs/");
    const docsSelect = page.locator("header starlight-theme-select select");
    await expect(docsSelect).toHaveValue("light");
    expect(await theme(page)).toBe("light");
    await docsSelect.selectOption("dark");

    await page.emulateMedia({ colorScheme: "light" });
    await page.goto("/");
    await expect(select(page)).toHaveValue("dark");
    expect(await theme(page)).toBe("dark");
    await select(page).selectOption("auto");
    expect(await theme(page)).toBe("light");

    await page.goto("/docs/");
    await expect(docsSelect).toHaveValue("auto");
  });

  test("Back shows the choice made in the docs, in the page and the select", async ({
    page,
  }) => {
    await page.emulateMedia({ colorScheme: "dark" });
    await page.goto("/");
    await page.locator("header nav a", { hasText: "Docs" }).click();
    await page
      .locator("header starlight-theme-select select")
      .selectOption("light");
    await page.goBack();
    await expect(page.locator("h1")).toHaveText(tagline);
    await expect(select(page)).toHaveValue("light");
    expect(await theme(page)).toBe("light");
  });

  test("a page kept whole by the browser takes the new choice too", async ({
    page,
  }) => {
    await page.emulateMedia({ colorScheme: "dark" });
    await page.goto("/");
    await page.evaluate(() => {
      localStorage.setItem("starlight-theme", "light");
      dispatchEvent(new PageTransitionEvent("pageshow", { persisted: true }));
    });
    await expect(select(page)).toHaveValue("light");
    expect(await theme(page)).toBe("light");
  });
});

test.describe("AC-11: access", () => {
  for (const theme of themes) {
    for (const [width, height] of [
      [1280, 800],
      [375, 812],
    ]) {
      test(`axe finds nothing at ${width} by ${height} in ${theme}`, async ({
        page,
      }) => {
        await page.setViewportSize({ width, height });
        await open(page, "/", theme);
        // Every fold open, so the settings inside are checked too.
        await page.locator("details").evaluateAll((nodes) =>
          nodes.forEach((node) => {
            node.removeAttribute("name");
            node.setAttribute("open", "");
          }),
        );
        const results = await new AxeBuilder({ page })
          .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"])
          .analyze();
        expect(
          results.violations.map(({ id, nodes }) => [
            id,
            nodes.map(({ target }) => target),
          ]),
        ).toEqual([]);
      });
    }

    test(`every control shows a 2px brand ring from the keyboard in ${theme}`, async ({
      page,
    }) => {
      await open(page, "/", theme);
      const total = await page
        .locator("a[href], button, select, summary")
        .evaluateAll(
          (nodes) => nodes.filter((node) => node.checkVisibility()).length,
        );
      const seen = new Set<string>();
      for (let step = 0; step < total; step += 1) {
        await page.keyboard.press("Tab");
        const ring = await page.evaluate(() => {
          const node = document.activeElement as HTMLElement;
          node.dataset.seen ??= String(
            document.querySelectorAll("[data-seen]").length,
          );
          const stretched = getComputedStyle(node, "::after");
          const own = getComputedStyle(node);
          const style = own.outlineStyle === "solid" ? own : stretched;
          return {
            id: `${node.dataset.seen} ${node.textContent?.trim()}`,
            outline: `${style.outlineStyle} ${style.outlineWidth} ${style.outlineColor}`,
          };
        });
        seen.add(ring.id);
        expect(ring.outline, ring.id).toBe(
          `solid 2px ${colour("brand", theme)}`,
        );
      }
      expect(seen.size).toBe(total);
    });
  }

  test("the first Tab stop skips to the content", async ({ page }) => {
    await page.goto("/");
    await page.keyboard.press("Tab");
    await expect(page.locator(":focus")).toHaveText("Skip to content");
    await page.keyboard.press("Enter");
    await expect(page.locator("main")).toBeFocused();
  });

  test("targets outside a sentence are at least 24 by 24", async ({ page }) => {
    await page.setViewportSize({ width: 375, height: 812 });
    await page.goto("/");
    const small = await page
      .locator(
        "header a, header select, .actions a, .services li, .alone, .copy, summary, footer a",
      )
      .evaluateAll((nodes) =>
        nodes
          .filter((node) => node.checkVisibility())
          .map((node) => ({
            text: node.textContent?.trim(),
            box: node.getBoundingClientRect(),
          }))
          .filter(({ box }) => box.width < 24 || box.height < 24)
          .map(({ text }) => text),
      );
    expect(small).toEqual([]);
  });
});

test.describe("AC-12: phones", () => {
  for (const width of [320, 375, 768, 1024]) {
    test(`nothing overflows at ${width}px`, async ({ page }) => {
      await page.setViewportSize({ width, height: 800 });
      await page.goto("/");
      for (const fold of await page.locator("summary").all()) {
        await fold.click();
        const overflow = await page.evaluate(() =>
          [
            document.documentElement,
            ...document.querySelectorAll("pre, .session, .badge, .top .wrap"),
          ]
            .filter((node) => node.scrollWidth > node.clientWidth)
            .map((node) => node.className || node.tagName),
        );
        expect(overflow).toEqual([]);
      }
    });
  }
});

test.describe("AC-13: light and without JavaScript", () => {
  test("asks for its own files only, and few of them", async ({
    page,
    baseURL,
  }) => {
    const requests: Array<{ url: string; type: string }> = [];
    page.on("request", (request) =>
      requests.push({ url: request.url(), type: request.resourceType() }),
    );
    await page.goto("/");
    await page.waitForLoadState("networkidle");

    const origin = new URL(baseURL ?? "").origin;
    expect(requests.filter(({ url }) => !url.startsWith(origin))).toEqual([]);
    const scripts = requests.filter(({ type }) => type === "script");
    expect(scripts.length).toBeLessThanOrEqual(1);
    for (const { url } of scripts) {
      expect(read(new URL(url).pathname).length).toBeLessThan(3 * 1024);
    }
    expect(
      requests
        .filter(({ type }) => type === "image")
        .map(({ url }) => new URL(url).pathname)
        .filter((file) => file !== "/favicon.svg"),
    ).toEqual([]);
  });

  test("HTML and CSS stay under 60 KB, inline scripts under 4 KB", () => {
    const html = read("index.html");
    const sheets = [...html.matchAll(/<link rel="stylesheet" href="([^"]+)"/g)];
    const css = sheets.map((match) => read(match[1])).join("");
    expect(css.length).toBeGreaterThan(0);
    expect(Buffer.byteLength(html + css)).toBeLessThanOrEqual(60 * 1024);
    const inline = [...html.matchAll(/<script>([\s\S]*?)<\/script>/g)]
      .map((match) => match[1])
      .join("");
    expect(inline.length).toBeGreaterThan(0);
    expect(Buffer.byteLength(inline)).toBeLessThanOrEqual(4 * 1024);
  });

  test("reads whole with JavaScript off, dark, with no dead control", async ({
    browser,
  }) => {
    const context = await browser.newContext({
      javaScriptEnabled: false,
      colorScheme: "light",
    });
    const page = await context.newPage();
    await page.goto("/");
    expect(await styles(page, "body", ["background-color"])).toEqual({
      "background-color": colour("bg", "dark"),
    });
    await expect(page.locator("select, button")).toHaveCount(5);
    for (const control of await page.locator("select, button").all()) {
      await expect(control).toBeHidden();
    }
    await expect(page.locator("#install code")).toBeVisible();
    for (const setup of await page.locator("details").all()) {
      if ((await setup.getAttribute("open")) === null) {
        await setup.locator("summary").click();
      }
      await expect(setup.locator("code")).toBeVisible();
    }
    await context.close();
  });

  test("the copy button copies the command as written", async ({
    page,
    context,
  }) => {
    await context.grantPermissions(["clipboard-read", "clipboard-write"]);
    await page.goto("/");
    const block = page.locator("#install [data-command]");
    await block.getByRole("button").click();
    await expect(block.getByRole("button")).toHaveText("Copied");
    await expect(page.getByRole("status")).toHaveText("Copied");
    expect(await page.evaluate(() => navigator.clipboard.readText())).toBe(
      blocks(docsPage("start/install"))[0],
    );
    await expect(block.getByRole("button")).toHaveText("Copy");
  });

  test("a refused clipboard selects the command instead", async ({ page }) => {
    await page.addInitScript(() => {
      Object.defineProperty(navigator, "clipboard", { value: undefined });
    });
    await page.goto("/");
    const block = page.locator("#install [data-command]");
    await block.getByRole("button").click();
    await expect(block.getByRole("button")).toHaveText("Selected");
    await expect(page.getByRole("status")).toContainText("Control C");
    expect(await page.evaluate(() => getSelection()?.toString().trim())).toBe(
      blocks(docsPage("start/install"))[0],
    );
  });
});

test.describe("AC-14: metadata", () => {
  test("title, description, canonical and previews", async ({ page }) => {
    await page.goto("/");
    await expect(page).toHaveTitle(title);
    const meta = (key: string) =>
      page
        .locator(`meta[name="${key}"], meta[property="${key}"]`)
        .getAttribute("content");
    expect(await meta("description")).toBe(description);
    expect(await meta("og:title")).toBe(title);
    expect(await meta("og:description")).toBe(description);
    expect(await meta("og:type")).toBe("website");
    expect(await meta("og:url")).toBe("https://orvano.dev/");
    expect(await meta("og:image")).toBe("https://orvano.dev/social-card.png");
    expect(await meta("og:image:alt")).toBe(socialCard.alt);
    expect(await meta("twitter:card")).toBe("summary_large_image");
    await expect(page.locator('link[rel="canonical"]')).toHaveAttribute(
      "href",
      "https://orvano.dev/",
    );
    await expect(page.locator('meta[name="robots"]')).toHaveCount(0);
  });

  test("the social card is a 1200 by 630 PNG", () => {
    const png = readFileSync(path.join(dist, "social-card.png"));
    expect(png.subarray(1, 4).toString()).toBe("PNG");
    expect([png.readUInt32BE(16), png.readUInt32BE(20)]).toEqual([
      socialCard.width,
      socialCard.height,
    ]);
  });

  test("the sitemap lists the page", () => {
    expect(read("sitemap-0.xml")).toContain("<loc>https://orvano.dev/</loc>");
  });
});

test.describe("AC-15: the machine readable docs stay as they were", () => {
  test("the page is in none of them", () => {
    expect(existsSync(path.join(dist, "index.md"))).toBe(false);
    for (const file of ["llms.txt", "llms-full.txt", "llms-small.txt"]) {
      const text = read(file);
      expect(text).not.toContain("(https://orvano.dev/)");
      expect(text).not.toContain(tagline);
    }
  });
});
