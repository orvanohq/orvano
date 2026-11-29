// The raw colour guard (spec 0004, "check-colours.mjs rules"). Every colour in website/src comes from
// a token in the generated src/styles/tokens.css, through var(--name).
//   node scripts/check-colours.mjs [root]   root defaults to website/; the tests point it at fixtures
// Reads .css, .astro and .ts files whole. In .md and .mdx it reads only style= values and <style>
// blocks, so prose such as "#123" and heading anchors never trip it.
import { readdir, readFile } from "node:fs/promises";
import path from "node:path";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(process.argv[2] ?? path.join(here, ".."));
const src = path.join(root, "src");
const exempt = path.join(src, "styles", "tokens.css");
const whole = new Set([".css", ".astro", ".ts"]);
const markup = new Set([".md", ".mdx"]);

const hex = /#(?:[0-9a-fA-F]{8}|[0-9a-fA-F]{6}|[0-9a-fA-F]{3,4})\b/g;
// A colour function counts only when it holds a literal number: rgb(var(--x)) is fine, rgb(0 0 0) is not.
const colourFunction =
  /\b(rgba?|hsla?|oklch|oklab|lab|lch|color)\(([^()]*(?:\([^()]*\)[^()]*)*)\)/g;
const hasLiteral = (args) => /\d/.test(args.replace(/var\([^()]*\)/g, ""));

async function* walk(dir) {
  const entries = await readdir(dir, { withFileTypes: true }).catch(() => []);
  for (const entry of entries) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) {
      yield* walk(full);
    } else {
      yield full;
    }
  }
}

/** The parts of a Markdown page that can hold CSS, as [offset, text] pairs. */
function styleParts(text) {
  const parts = [];
  for (const m of text.matchAll(/<style\b[^>]*>([\s\S]*?)<\/style>/g)) {
    parts.push([m.index + m[0].indexOf(m[1]), m[1]]);
  }
  for (const m of text.matchAll(
    /\bstyle\s*=\s*(?:"([^"]*)"|'([^']*)'|\{\{([\s\S]*?)\}\})/g,
  )) {
    const value = m[1] ?? m[2] ?? m[3] ?? "";
    parts.push([m.index + m[0].indexOf(value), value]);
  }
  return parts;
}

const problems = [];
for await (const file of walk(src)) {
  const ext = path.extname(file);
  if (file === exempt || !(whole.has(ext) || markup.has(ext))) continue;
  const text = await readFile(file, "utf8");
  const parts = whole.has(ext) ? [[0, text]] : styleParts(text);
  const lineAt = (offset) => text.slice(0, offset).split("\n").length;
  const where = (offset) =>
    `${path.relative(process.cwd(), file)}:${lineAt(offset)}`;

  for (const [start, part] of parts) {
    for (const m of part.matchAll(hex)) {
      problems.push(`${where(start + m.index)} hex colour: ${m[0]}`);
    }
    for (const m of part.matchAll(colourFunction)) {
      if (hasLiteral(m[2])) {
        problems.push(
          `${where(start + m.index)} colour function with a literal: ${m[0]}`,
        );
      }
    }
  }
}

if (problems.length > 0) {
  console.error(
    "Raw colours found. Use a token through var(--name) instead (see docs/design/design-system/README.md):",
  );
  for (const problem of problems) console.error(`  ${problem}`);
  process.exit(1);
}
console.log("No raw colours in src outside tokens.css.");
