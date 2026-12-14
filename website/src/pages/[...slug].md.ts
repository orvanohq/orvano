/**
 * Every docs page as Markdown (spec 0085, AC-6): /docs/start/mcp/ is also /docs/start/mcp.md, and the overview
 * page /docs/ is /docs.md. The body is the page's segment of llms-full.txt, made by the very function the
 * starlight-llms-txt plugin uses for that file, so a page's Markdown is always a verbatim slice of it (AC-8).
 * The package exports only ".", so the function is imported from its installed source file; the plugin is pinned
 * to one exact version in package.json for that reason.
 */
import type { APIRoute, GetStaticPaths } from "astro";
import { getCollection, type CollectionEntry } from "astro:content";
import { entryToSimpleMarkdown } from "../../node_modules/starlight-llms-txt/entryToSimpleMarkdown.ts";

interface Props {
  entry: CollectionEntry<"docs">;
}

export const prerender = true;

export const getStaticPaths = (async () => {
  const docs = await getCollection("docs", (entry) => !entry.data.draft);
  return docs.map((entry) => ({
    params: { slug: entry.id },
    props: { entry },
  }));
}) satisfies GetStaticPaths;

export const GET: APIRoute<Props> = async (context) => {
  const { entry } = context.props;
  // The same title and blockquote rule as the plugin's generator.ts.
  const segment = [`# ${entry.data.hero?.title || entry.data.title}`];
  const description = entry.data.hero?.tagline || entry.data.description;
  if (description) segment.push(`> ${description}`);
  segment.push(await entryToSimpleMarkdown(entry, context, false));
  return new Response(`${segment.join("\n\n")}\n`, {
    headers: { "Content-Type": "text/markdown; charset=utf-8" },
  });
};
