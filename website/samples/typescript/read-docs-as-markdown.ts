// Reads the Orvano docs the way an agent does: the llms.txt index first, then one page as Markdown.
// Run it with Node 26: node read-docs-as-markdown.ts
// Set DOCS_URL to read another copy of the docs site, for example one you serve yourself.
const docsUrl = process.env.DOCS_URL ?? "https://orvano.dev";

const index = await fetch(new URL("/llms.txt", docsUrl));
if (!index.ok) {
  console.error(`The docs site answered ${index.status} for /llms.txt.`);
  process.exit(1);
}
const text = await index.text();

// The index lists the pages under one "## <group>" heading per sidebar group. Take the first link after the first
// heading: the links in the opening paragraph point at pages the abridged file leaves out.
const firstGroup = text.indexOf("\n## ");
const pageUrl = /\]\((\S+?\.md)\)/.exec(text.slice(firstGroup))?.[1];
if (firstGroup < 0 || pageUrl === undefined) {
  console.error("No page link found under a heading in llms.txt.");
  process.exit(1);
}

const page = await fetch(pageUrl);
if (!page.ok) {
  console.error(`The docs site answered ${page.status} for ${pageUrl}.`);
  process.exit(1);
}

// Every page's Markdown opens with "# <title>".
const markdown = await page.text();
const title = markdown.split("\n", 1)[0]?.replace(/^# /, "");
console.log(`${pageUrl}: ${title}`);
