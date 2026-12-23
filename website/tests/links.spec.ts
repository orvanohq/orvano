import { existsSync, readdirSync, readFileSync, statSync } from "node:fs";
import path from "node:path";

import { expect, test } from "@playwright/test";

import { websiteRoot } from "./helpers";

// Spec 0099: every link inside the built site (AC-14), every docs address the rest of the repository holds (AC-15) and
// what the build writes (AC-24). It reads website/dist from disk, so build first; no browser is involved.

const dist = path.join(websiteRoot, "dist");
const repoRoot = path.resolve(websiteRoot, "..");
const site = "https://orvano.dev";

function walk(dir: string, skip: (full: string) => boolean = () => false) {
  const files: string[] = [];
  for (const entry of readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (skip(full)) continue;
    if (entry.isDirectory()) files.push(...walk(full, skip));
    else if (entry.isFile()) files.push(full);
  }
  return files;
}

const decode = (text: string) =>
  text
    .replaceAll("&quot;", '"')
    .replaceAll("&#39;", "'")
    .replaceAll("&#38;", "&")
    .replaceAll("&amp;", "&");

/** The built file an address on the site serves, or null. A folder serves its index.html, as every static host does. */
function builtFile(pathname: string): string | null {
  const full = path.join(dist, decodeURIComponent(pathname));
  if (!full.startsWith(dist) || !existsSync(full)) return null;
  if (!statSync(full).isDirectory()) return full;
  const index = path.join(full, "index.html");
  // A page's own address ends in a slash: without it a host answers a redirect at best.
  return pathname.endsWith("/") && existsSync(index) ? index : null;
}

const idCache = new Map<string, Set<string>>();
function idsOf(file: string): Set<string> {
  let ids = idCache.get(file);
  if (!ids) {
    ids = new Set(
      [...readFileSync(file, "utf8").matchAll(/\sid="([^"]+)"/g)].map((m) =>
        decode(m[1]),
      ),
    );
    idCache.set(file, ids);
  }
  return ids;
}

/** Why an address on the site is broken, or null when it is fine. */
function problem(address: URL): string | null {
  const file = builtFile(address.pathname);
  if (!file) return "no such page or file";
  const anchor = decodeURIComponent(address.hash.slice(1));
  if (anchor === "" || !file.endsWith(".html")) return null;
  return idsOf(file).has(anchor) ? null : `no anchor #${anchor}`;
}

test.describe("AC-14: links inside the site", () => {
  test("every href and src names a page, a file and an anchor that exist", () => {
    const pages = walk(dist).filter((file) => file.endsWith(".html"));
    expect(pages.length).toBeGreaterThan(100);
    const broken = new Set<string>();
    let checked = 0;
    for (const page of pages) {
      const served = `/${path.relative(dist, page).split(path.sep).join("/")}`;
      const base = new URL(served.replace(/index\.html$/, ""), site);
      // Code a page shows may hold an href of its own; the 404 page names an address no host serves as a page.
      const html = readFileSync(page, "utf8")
        .replace(/<pre[\s>][\s\S]*?<\/pre>/g, "")
        .replace(/<code[\s>][\s\S]*?<\/code>/g, "")
        .replace(`href="${site}/404/"`, "");
      for (const [, value] of html.matchAll(/\s(?:href|src)="([^"]*)"/g)) {
        const address = URL.parse(decode(value), base);
        if (!address || address.origin !== site) continue;
        checked++;
        const why = problem(address);
        if (why) broken.add(`${base.pathname} links to ${value}: ${why}`);
      }
    }
    // The same pages as Markdown, and the llms.txt files: the links a reader's agent follows.
    const texts = walk(dist).filter((file) => /\.(md|txt)$/.test(file));
    for (const file of texts) {
      const served = `/${path.relative(dist, file).split(path.sep).join("/")}`;
      const text = readFileSync(file, "utf8").replace(
        /^( *)(`{3,}).*\n[\s\S]*?\n\1\2$/gm,
        "",
      );
      for (const [, value] of text.matchAll(/\]\(([^()\s]+)\)/g)) {
        const address = URL.parse(value, new URL(served, site));
        if (!address || address.origin !== site) continue;
        checked++;
        const why = problem(address);
        if (why) broken.add(`${served} links to ${value}: ${why}`);
      }
    }
    expect(texts.length).toBeGreaterThan(100);
    expect(checked).toBeGreaterThan(10_000);
    expect([...broken]).toEqual([]);
  });
});

test.describe("AC-15: docs addresses outside the site", () => {
  const roots = [
    "contract",
    "console/src",
    "server/src",
    "cli",
    "deploy",
    "templates",
    "skills",
    "sdks",
    "runtimes",
  ];
  const skippedFolders = new Set([
    "node_modules",
    "bin",
    "obj",
    "dist",
    "build",
    "generated",
    "Generated",
    ".dart_tool",
    "test",
    "tests",
  ]);
  const skip = (full: string) => {
    const name = path.basename(full);
    return (
      skippedFolders.has(name) ||
      /(Tests|\.IntegrationTests)$/.test(name) ||
      /\.(test|spec)\.tsx?$/.test(name) ||
      name === "AGENTS.md" ||
      name === "CLAUDE.md"
    );
  };
  // `/docs/...` at the start of a quoted string or link target, or after the site's name. `/v1/docs/` and `../docs/` differ
  // in what stands before them, so they never match.
  const address = /(?:orvano\.dev|["'`(]|: )(\/docs\/[^\s"'`()<>|\\]*)/g;

  // The start of an address the code finishes elsewhere.
  const prefixes = new Set(["console/src/overview/snippets.ts /docs/sdks/"]);

  test("every one names a page and an anchor that exist", () => {
    const files = [
      ...roots.flatMap((root) => walk(path.join(repoRoot, root), skip)),
      ...readdirSync(repoRoot)
        .filter((name) => name.endsWith(".md") && !skip(name))
        .map((name) => path.join(repoRoot, name)),
    ].filter((file) =>
      /\.(ts|tsx|cs|dart|js|mjs|json|ya?ml|md|sh|toml|example|html|sbn|txt)$|Caddyfile|Dockerfile/.test(
        file,
      ),
    );
    const broken: string[] = [];
    let checked = 0;
    for (const file of files) {
      const text = readFileSync(file, "utf8");
      if (!text.includes("/docs/")) continue;
      for (const match of text.matchAll(address)) {
        // An address built in code is checked up to its first built part.
        const built = /[${[*]/.exec(match[1]);
        let link = built ? match[1].slice(0, built.index) : match[1];
        link = link.replace(/[.,;:]+$/, "").replace(/#$/, "");
        if (built && !link.endsWith("/") && !link.includes("#"))
          link = link.slice(0, link.lastIndexOf("/") + 1);
        if (built && link === "/docs/") continue;
        checked++;
        const from = path.relative(repoRoot, file).split(path.sep).join("/");
        if (prefixes.has(`${from} ${link}`)) continue;
        const why = problem(new URL(link, site));
        if (why) {
          const line = text.slice(0, match.index).split("\n").length;
          broken.push(`${from}:${line} ${match[1]}: ${why}`);
        }
      }
    }
    expect(checked).toBeGreaterThan(300);
    expect(broken).toEqual([]);
  });
});

test.describe("AC-24: the build is ready to be served at /docs", () => {
  test("it writes only the docs, their assets and files at the root", () => {
    const allowed = ["_astro", "_llms-txt", "docs", "pagefind", "schema"];
    const folders = readdirSync(dist, { withFileTypes: true })
      .filter((entry) => entry.isDirectory())
      .map((entry) => entry.name)
      .filter((name) => !allowed.includes(name));
    expect(folders).toEqual([]);
  });
});
