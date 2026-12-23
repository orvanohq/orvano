// @ts-check
// The starlight-llms-txt options (spec 0085): the llms.txt index built from the sidebar and each page's front matter,
// one set per sidebar group, and the pages llms-small.txt leaves out. Read by astro.config.mjs when the config loads;
// a sidebar slug with no page, or a page with no title, throws and so fails the build.
import { existsSync, readFileSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { parse } from "yaml";

import { generatedReference } from "./sidebar.mjs";

const here = path.dirname(fileURLToPath(import.meta.url));
const pagesRoot = path.join(here, "src", "content", "docs");

/** The site every link in llms.txt starts with; equal to `site` in astro.config.mjs. */
export const site = "https://orvano.dev";

/** Pages llms-small.txt leaves out (spec 0085, *Small exclusions*); each stays in llms-full.txt, its set and its .md. */
export const smallExclusions = [
  "docs/api/errors",
  "docs/cli/commands",
  "docs/storage/console",
  "docs/realtime/console",
  "docs/functions/console",
  "docs/start/ai-console",
];

/** The generated API reference (spec 0099), left out the same way; the preamble names it by its first page. */
export const referenceExclusions = generatedReference;

/**
 * The front matter of the page with this sidebar slug.
 * @param {string} slug
 * @returns {{ title: string, description?: string }}
 */
export function pageMatter(slug) {
  const candidates = [".mdx", ".md", "/index.mdx", "/index.md"].map((ending) =>
    path.join(pagesRoot, slug + ending),
  );
  const file = candidates.find((candidate) => existsSync(candidate));
  if (!file) {
    throw new Error(
      `The sidebar names "${slug}", but no page file exists for it under src/content/docs/.`,
    );
  }
  const text = readFileSync(file, "utf8").replace(/\r\n/g, "\n");
  const match = text.match(/^---\n([\s\S]*?)\n---\n/);
  const matter = match ? parse(match[1]) : null;
  if (
    !matter ||
    typeof matter.title !== "string" ||
    matter.title.trim() === ""
  ) {
    throw new Error(
      `The page ${path.relative(here, file)} has no title in its front matter.`,
    );
  }
  return {
    title: matter.title,
    description:
      typeof matter.description === "string" ? matter.description : undefined,
  };
}

/** @param {string} slug */
const markdownUrl = (slug) => `${site}/${slug}.md`;

/**
 * The plugin options for this sidebar.
 * @param {Array<{ label: string, items: Array<{ slug: string }> }>} sidebar
 */
export function llmsOptions(sidebar) {
  for (const group of sidebar) {
    for (const item of group.items) {
      if (typeof item?.slug !== "string") {
        throw new Error(
          `Sidebar group "${group.label}" holds an item that is not { slug }; llms.config.mjs reads only slugs.`,
        );
      }
    }
  }

  const excluded = smallExclusions
    .map((slug) => `[${pageMatter(slug).title}](${markdownUrl(slug)})`)
    .join(", ");
  const preamble = [
    "These are the Orvano docs as Markdown for AI agents. Every page is also served as Markdown: add `.md` to its path without the trailing slash (`https://orvano.dev/docs/start/mcp.md`).",
    "The code samples on the pages are files that CI compiles and type checks against the SDKs, and every `orvano` command and `/v1` request written in a page is checked against the CLI and the API contract. Example addresses use `https://orvano.example.com`; put your own server's address in its place.",
    "A connected agent can also search and read these pages on any Orvano server through MCP (`search_docs`, `get_doc`).",
    `The abridged file leaves out the generated reference lists and the console tours: ${excluded}, the event list and the API reference (start at [${pageMatter(referenceExclusions[0]).title}](${markdownUrl(referenceExclusions[0])})).`,
  ].join(" ");

  const index = sidebar.map((group) => {
    const lines = group.items.map(({ slug }) => {
      const { title, description } = pageMatter(slug);
      return `- [${title}](${markdownUrl(slug)})${description ? `: ${description}` : ""}`;
    });
    return `## ${group.label}\n\n${lines.join("\n")}`;
  });

  return {
    projectName: "Orvano",
    description: pageMatter("docs").description,
    details: [preamble, ...index].join("\n\n"),
    customSets: sidebar.map((group) => ({
      label: group.label,
      paths: group.items.map(({ slug }) => slug),
      description: `The ${group.label} pages of the Orvano docs.`,
    })),
    exclude: [...smallExclusions, ...referenceExclusions],
    optionalLinks: [
      {
        label: "orvano.json schema",
        url: `${site}/schema/orvano.json`,
        description:
          "The JSON Schema every orvano.json names (config as code).",
      },
    ],
    customSelectors: { all: [".sl-anchor-link"] },
  };
}
