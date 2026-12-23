import { readdirSync, readFileSync } from "node:fs";
import path from "node:path";

import { expect, test, type APIRequestContext } from "@playwright/test";
import { parse } from "yaml";

import { referenceExclusions, smallExclusions } from "../llms.config.mjs";
import { sidebar } from "../sidebar.mjs";

import { websiteRoot } from "./helpers";

// Spec 0085, machine readable docs. Each block names the acceptance criterion it locks.
// Everything here reads the built site through `astro preview`, so build first.

const docsRoot = path.join(websiteRoot, "src/content/docs");
const site = "https://orvano.dev";

interface Page {
  id: string;
  source: string;
  title: string;
  description: string | undefined;
}

/** A page id is its path under src/content/docs/ without the extension and a final `/index` (AC-8). */
function readPages(): Page[] {
  const pages: Page[] = [];
  const walk = (dir: string) => {
    for (const entry of readdirSync(dir, { withFileTypes: true })) {
      const full = path.join(dir, entry.name);
      if (entry.isDirectory()) walk(full);
      else if (/\.mdx?$/.test(entry.name)) {
        const relative = path
          .relative(docsRoot, full)
          .split(path.sep)
          .join("/")
          .replace(/\.mdx?$/, "")
          .replace(/\/index$/, "");
        const source = readFileSync(full, "utf8");
        const matter = /^---\n([\s\S]*?)\n---/.exec(source);
        if (!matter) throw new Error(`${relative} has no front matter`);
        const data = parse(matter[1]) as {
          title: string;
          description?: string;
          draft?: boolean;
        };
        if (data.draft) continue;
        pages.push({
          id: relative,
          source,
          title: data.title,
          description: data.description,
        });
      }
    }
  };
  walk(docsRoot);
  return pages.sort((a, b) => a.id.localeCompare(b.id));
}

const pages = readPages();
const byId = new Map(pages.map((page) => [page.id, page]));

/** The plugin's set slug for a sidebar label (GitHub slug: lower case, spaces to hyphens). */
const setSlug = (label: string) => label.toLowerCase().replace(/\s+/g, "-");

/** A page heading as the plugin writes it: the line `# <title>` followed by a blank line. */
const heading = (title: string) => `\n# ${title}\n\n`;

async function text(request: APIRequestContext, url: string) {
  const response = await request.get(url);
  expect(response.status(), url).toBe(200);
  return {
    body: await response.text(),
    type: response.headers()["content-type"] ?? "",
  };
}

test.describe("AC-2: llms.txt indexes every page once, in sidebar order", () => {
  test("the index opens with the title and blockquote and lists each group's pages", async ({
    request,
  }) => {
    const { body, type } = await text(request, "/llms.txt");
    expect(type).toContain("text/plain");
    expect(
      body.startsWith(
        "# Orvano\n\n> Orvano is a backend you host yourself, built so AI coding agents can use all of it.\n",
      ),
    ).toBe(true);

    const headings = [...body.matchAll(/^## (.+)$/gm)].map((m) => m[1]);
    expect(headings).toEqual([
      ...sidebar.map((group) => group.label),
      "Documentation Sets",
      "Notes",
      "Optional",
    ]);

    const listed: string[] = [];
    for (const group of sidebar) {
      const start = body.indexOf(`\n## ${group.label}\n`);
      const end = body.indexOf("\n## ", start + 1);
      const section = body.slice(start, end);
      const lines = section.split("\n").filter((line) => line.startsWith("- "));
      const expected = group.items.map(({ slug }) => {
        const page = byId.get(slug);
        if (!page)
          throw new Error(`the sidebar names ${slug}, which is no page`);
        const link = `- [${page.title}](${site}/${slug}.md)`;
        return page.description ? `${link}: ${page.description}` : link;
      });
      expect(lines, group.label).toEqual(expected);
      listed.push(...group.items.map(({ slug }) => slug));
    }

    expect(new Set(listed).size, "a page is listed twice").toBe(listed.length);
    expect([...listed].sort()).toEqual(pages.map((page) => page.id).sort());
  });

  test("every .md link in the index answers", async ({ request }) => {
    const { body } = await text(request, "/llms.txt");
    const links = [
      ...body.matchAll(/\]\((https:\/\/orvano\.dev\/[^)]+\.md)\)/g),
    ].map((m) => m[1].slice(site.length));
    expect(links.length).toBeGreaterThanOrEqual(pages.length);
    for (const link of links) {
      const response = await request.get(link);
      expect(response.status(), link).toBe(200);
    }
  });
});

test.describe("AC-3: llms-full.txt holds every page and no markup", () => {
  test("it opens with its system line and leaks nothing", async ({
    request,
  }) => {
    const { body, type } = await text(request, "/llms-full.txt");
    expect(type).toContain("text/plain");
    expect(
      body.startsWith(
        "<SYSTEM>This is the full developer documentation for Orvano</SYSTEM>\n\n",
      ),
    ).toBe(true);
    expect(body.endsWith("\n")).toBe(false);

    // Markup leaks are looked for in prose: outside code blocks and inline code, where a page may name a tag.
    let fence: string | null = null;
    const prose: string[] = [];
    for (const line of body.split("\n")) {
      const marker = /^\s*(`{3,}|~{3,})/.exec(line)?.[1];
      if (marker) {
        if (fence === null) fence = marker;
        else if (line.trim() === marker && marker.length >= fence.length)
          fence = null;
        continue;
      }
      if (fence === null) prose.push(line.replace(/(`+)[^`]*?\1/g, ""));
    }
    expect(prose.filter((line) => /^import\s/.test(line))).toEqual([]);
    for (const leak of [
      "<Sample",
      "<Starter",
      "<ErrorList",
      "Section titled",
      "<!--",
    ]) {
      expect(
        prose.filter((line) => line.includes(leak)),
        leak,
      ).toEqual([]);
    }
  });
});

test.describe("AC-4: one set per sidebar group", () => {
  for (const group of sidebar) {
    test(`the ${group.label} set holds exactly its pages`, async ({
      request,
    }) => {
      const { body, type } = await text(
        request,
        `/_llms-txt/${setSlug(group.label)}.txt`,
      );
      expect(type).toContain("text/plain");
      expect(
        body.startsWith(
          `<SYSTEM>${group.label}: The ${group.label} pages of the Orvano docs.</SYSTEM>\n`,
        ),
      ).toBe(true);
      const own = new Set(group.items.map(({ slug }) => byId.get(slug)?.title));
      for (const title of own) {
        expect(body.includes(heading(title ?? "")), `${title} missing`).toBe(
          true,
        );
      }
      for (const page of pages) {
        if (own.has(page.title)) continue;
        expect(
          body.includes(heading(page.title)),
          `${page.id} should not be here`,
        ).toBe(false);
      }
    });
  }
});

test.describe("AC-5: llms-small.txt leaves out the excluded pages and stays small", () => {
  test("it holds every other page's heading and is at most 80 percent of the full file", async ({
    request,
  }) => {
    const small = await text(request, "/llms-small.txt");
    const full = await text(request, "/llms-full.txt");
    expect(small.type).toContain("text/plain");
    expect(
      small.body.startsWith(
        "<SYSTEM>This is the abridged developer documentation for Orvano</SYSTEM>\n",
      ),
    ).toBe(true);

    const excluded = new Set<string>([
      ...smallExclusions,
      ...referenceExclusions,
    ]);
    const keptTitles = new Set(
      pages.filter((page) => !excluded.has(page.id)).map((page) => page.title),
    );
    for (const page of pages) {
      if (excluded.has(page.id)) {
        if (keptTitles.has(page.title)) continue;
        expect(
          small.body.includes(heading(page.title)),
          `${page.id} is excluded`,
        ).toBe(false);
      } else {
        expect(
          small.body.includes(heading(page.title)),
          `${page.id} missing`,
        ).toBe(true);
      }
    }

    const size = (s: string) => Buffer.byteLength(s, "utf8");
    expect(size(small.body)).toBeLessThanOrEqual(size(full.body) * 0.8);
  });
});

test.describe("AC-6, AC-7, AC-8: every page as Markdown, a slice of llms-full.txt", () => {
  test("every page's .md is served as Markdown and found verbatim in llms-full.txt", async ({
    request,
  }) => {
    const { body: full } = await text(request, "/llms-full.txt");
    for (const page of pages) {
      const { body, type } = await text(request, `/${page.id}.md`);
      expect(type, page.id).toContain("text/markdown");
      expect(
        body.endsWith("\n") && !body.endsWith("\n\n"),
        `${page.id} final newline`,
      ).toBe(true);
      expect(
        body.startsWith(`# ${page.title}\n\n`),
        `${page.id} opens with its title`,
      ).toBe(true);
      expect(
        full.includes(body.slice(0, -1)),
        `${page.id} is not in llms-full.txt`,
      ).toBe(true);
    }
  });

  test("no Markdown page answers for a page that does not exist", async ({
    request,
  }) => {
    const response = await request.get("/docs/no-such-page.md");
    expect(response.status()).toBe(404);
  });

  test("every docs page links its Markdown from its head, and the 404 page does not", async ({
    request,
  }) => {
    for (const page of pages) {
      const url = page.id === "docs" ? "/docs/" : `/${page.id}/`;
      const { body } = await text(request, url);
      expect(body, page.id).toMatch(
        new RegExp(
          `<link rel="alternate" type="text/markdown" href="/${page.id}\\.md"\\s*/?>`,
        ),
      );
    }
    const missing = await request.get("/404.html");
    expect(await missing.text()).not.toContain('type="text/markdown"');
  });
});

test.describe("AC-9: samples and starters reach the Markdown intact", () => {
  const sampleLanguages: Record<string, string> = {
    ".ts": "ts",
    ".tsx": "tsx",
    ".dart": "dart",
    ".cs": "csharp",
    ".csproj": "xml",
    ".json": "json",
  };
  const starterLanguages: Record<string, string> = {
    ".js": "js",
    ".json": "json",
    ".dart": "dart",
    ".yaml": "yaml",
    ".cs": "csharp",
    ".csproj": "xml",
  };
  const ending = (file: string) => {
    const base = file.split("/").at(-1) ?? file;
    return base.slice(base.lastIndexOf("."));
  };

  /** True when `code` sits whole between a fence line tagged `lang` and its closing line. */
  function inFence(markdown: string, lang: string, code: string): boolean {
    const open = new RegExp(`^([ \\t]*)(\`{3,})${lang}\\b.*$`, "gm");
    for (const match of markdown.matchAll(open)) {
      const start = (match.index ?? 0) + match[0].length + 1;
      const close = markdown.indexOf(`\n${match[1]}${match[2]}\n`, start - 1);
      const closeAtEnd = markdown.endsWith(`\n${match[1]}${match[2]}`)
        ? markdown.length - match[1].length - match[2].length - 1
        : -1;
      const end = close >= 0 ? close : closeAtEnd;
      if (end >= 0 && markdown.slice(start, end) === code) return true;
    }
    return false;
  }

  const shown = pages.flatMap((page) => {
    const items: { page: Page; file: string; code: string; lang: string }[] =
      [];
    for (const m of page.source.matchAll(
      /<Sample\s[^>]*?file="([^"]+)"[^>]*>/g,
    )) {
      const raw = readFileSync(path.join(websiteRoot, "samples", m[1]), "utf8");
      items.push({
        page,
        file: m[1],
        code: raw.endsWith("\n") ? raw.slice(0, -1) : raw,
        lang: sampleLanguages[ending(m[1])],
      });
    }
    for (const m of page.source.matchAll(
      /<Starter\s[^>]*?runtime="([^"]+)"[^>]*?file="([^"]+)"[^>]*>/g,
    )) {
      const raw = readFileSync(
        path.join(websiteRoot, "..", "runtimes", m[1], "template", m[2]),
        "utf8",
      );
      items.push({
        page,
        file: `${m[1]}/${m[2]}`,
        code: raw.trimEnd(),
        lang: starterLanguages[ending(m[2])],
      });
    }
    return items;
  });

  test("the pages show samples and starters", () => {
    expect(shown.length).toBeGreaterThan(40);
    expect(shown.filter((item) => item.lang === undefined)).toEqual([]);
  });

  test("each one is found byte for byte in a fence tagged with its language", async ({
    request,
  }) => {
    const cache = new Map<string, string>();
    const failures: string[] = [];
    for (const item of shown) {
      let markdown = cache.get(item.page.id);
      if (markdown === undefined) {
        markdown = (await text(request, `/${item.page.id}.md`)).body;
        cache.set(item.page.id, markdown);
      }
      if (!inFence(markdown, item.lang, item.code)) {
        failures.push(`${item.page.id}: ${item.file} (${item.lang})`);
      }
    }
    expect(failures).toEqual([]);
  });
});
