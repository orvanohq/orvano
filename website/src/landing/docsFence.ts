/**
 * Reads one fenced code block out of a docs page's Markdown (spec 0100, "Docs snippets"), so the landing page never
 * holds its own copy of a command. Anything unexpected throws and so fails the build, naming the page and the heading.
 */
export interface FencePick {
  /** The page's slug, as sidebar.mjs writes it. Used in the error text. */
  page: string;
  /** The heading the block stands under, or null for the text before the first heading. */
  heading: string | null;
  /** The fence's language tag. */
  lang: string;
  /** What the block must start with, so a reordered page cannot hand over another command. */
  startsWith: string;
}

const fenceLine = /^(`{3,}|~{3,})(.*)$/;
const headingLine = /^#{1,6}\s+(.+?)\s*#*$/;

export function docsFence(markdown: string, pick: FencePick): string {
  const { page, heading, lang, startsWith } = pick;
  const place =
    heading === null ? `the intro of ${page}` : `"${heading}" on ${page}`;
  const fail = (what: string) =>
    new Error(`Landing page snippet from ${place}: ${what}`);

  const lines = markdown
    .replace(/\r\n/g, "\n")
    .replace(/^---\n[\s\S]*?\n---\n/, "")
    .split("\n");

  let section: string | null = null;
  let seen = heading === null ? 1 : 0;
  let open: { mark: string; wanted: boolean; body: string[] } | null = null;
  const found: string[] = [];

  for (const line of lines) {
    const fence = fenceLine.exec(line);
    if (open) {
      const closes =
        fence !== null &&
        fence[1].startsWith(open.mark) &&
        fence[2].trim() === "";
      if (!closes) {
        open.body.push(line);
      } else {
        if (open.wanted) found.push(open.body.join("\n"));
        open = null;
      }
      continue;
    }
    if (fence) {
      const tag = fence[2].trim().split(/\s+/)[0];
      open = {
        mark: fence[1],
        wanted: section === heading && tag === lang,
        body: [],
      };
      continue;
    }
    const title = headingLine.exec(line);
    if (title) {
      section = title[1];
      if (section === heading) seen += 1;
    }
  }

  if (seen === 0) throw fail("the page has no such heading.");
  if (seen > 1) throw fail("the page has this heading more than once.");
  const [text] = found;
  if (text === undefined) throw fail(`no ${lang} code block stands there.`);
  if (!text.startsWith(startsWith)) {
    throw fail(
      `the ${lang} block starts with "${text.split("\n")[0].slice(0, 40)}", not "${startsWith}".`,
    );
  }
  return text;
}
