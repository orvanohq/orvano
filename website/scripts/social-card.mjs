// @ts-check
// Renders public/social-card.png, the landing page's social preview (spec 0100): the design system's cover art and the
// tagline, from tokens.css and the site's own fonts, in the Playwright Chromium. Run it after a change to either:
//   pnpm --filter @orvano/website social-card
import { readFileSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { chromium } from "@playwright/test";
import { socialCard, tagline } from "../src/landing/content.ts";

const root = path.join(path.dirname(fileURLToPath(import.meta.url)), "..");
const tokens = readFileSync(path.join(root, "src/styles/tokens.css"), "utf8");
const { width, height } = socialCard;

/** @param {400 | 600} weight */
function fontFace(weight) {
  const file = path.join(
    root,
    `node_modules/@fontsource/ibm-plex-sans/files/ibm-plex-sans-latin-${weight}-normal.woff2`,
  );
  const data = readFileSync(file).toString("base64");
  return `@font-face { font-family: "IBM Plex Sans"; font-weight: ${weight}; src: url(data:font/woff2;base64,${data}) format("woff2"); }`;
}

// The cover's dot grid (docs/design/design-system/cover.html): 24px pitch, 2px dots, doubled for this size.
const dots = [];
for (let y = 48; y < height; y += 48) {
  for (let x = 24; x < 560; x += 48) {
    if (x < 200 || y > 460) dots.push(`<circle cx="${x}" cy="${y}" r="4"/>`);
  }
}

const html = `<!doctype html><html lang="en" data-theme="light"><head><meta charset="utf-8"><style>
${fontFace(400)} ${fontFace(600)} ${tokens}
body { margin: 0; width: ${width}px; height: ${height}px; overflow: hidden; background: var(--bg); color: var(--ink); font-family: var(--font-sans); }
svg { position: absolute; right: 0; top: 0; }
div { position: absolute; left: 72px; bottom: 72px; width: 560px; }
strong { display: block; font-size: 136px; line-height: 1; font-weight: 600; letter-spacing: -0.02em; }
p { margin: 28px 0 0; font-size: 36px; line-height: 46px; color: var(--ink-muted); text-wrap: balance; }
</style></head><body>
<svg width="560" height="${height}" aria-hidden="true">
<g fill="var(--brand)">${dots.join("")}</g>
<rect x="212" y="-20" width="160" height="456" rx="20" fill="var(--brand)"/>
<rect x="396" y="-20" width="200" height="264" rx="20" fill="var(--ink)"/>
<rect x="396" y="268" width="200" height="400" rx="20" fill="var(--brand-subtle)"/>
</svg>
<div><strong>Orvano</strong><p>${tagline}</p></div>
</body></html>`;

const browser = await chromium.launch();
try {
  const page = await browser.newPage({ viewport: { width, height } });
  await page.setContent(html);
  await page.evaluate("document.fonts.ready.then(() => null)");
  const out = path.join(root, "public", socialCard.path);
  await page.screenshot({ path: out });
  console.log(`Wrote ${path.relative(root, out)}.`);
} finally {
  await browser.close();
}
