import { mkdir, readFile, writeFile } from "node:fs/promises";
import path from "node:path";

import type { Plugin } from "vite";

import { documentTitle, notFoundPage, pages } from "../src/router/pages.ts";
import { themeScript } from "../src/shell/theme-script.ts";

function escapeHtml(text: string): string {
  return text
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;");
}

function withTitle(html: string, title: string): string {
  const tag = `<title>${escapeHtml(documentTitle(title))}</title>`;
  if (!/<title>[^<]*<\/title>/.test(html)) {
    throw new Error("index.html has no <title> for the page plugin to set.");
  }
  return html.replace(/<title>[^<]*<\/title>/, tag);
}

/**
 * The console's page plugin (spec 0074, "Serving and routing"). On every `index.html` it puts the theme script first
 * in `<head>`, so the theme holds from the first paint. After a build it writes one `<path>/index.html` per page in
 * `src/router/pages.ts`, each with its own `<title>`, and `404.html`, so the host's static rules (spec 0003) serve
 * every page, and every reload and deep link, with its title before JavaScript runs.
 */
export function pagesPlugin(): Plugin {
  let outDir = "";
  return {
    name: "orvano-console-pages",
    enforce: "post",
    configResolved(config) {
      outDir = path.resolve(config.root, config.build.outDir);
    },
    // The dev server answers `/console` with 404; the host redirects it to `/console/` (spec 0003), so do the same.
    configureServer(server) {
      server.middlewares.use((req, res, next) => {
        const [pathname, query] = (req.url ?? "").split("?", 2);
        if (pathname === "/console") {
          res.statusCode = 308;
          res.setHeader("Location", `/console/${query ? `?${query}` : ""}`);
          res.end();
          return;
        }
        next();
      });
    },
    transformIndexHtml: {
      order: "pre",
      handler: (html) =>
        html.replace(
          /(<meta charset="utf-8" \/>)/,
          `$1\n    <script>${themeScript}</script>`,
        ),
    },
    async writeBundle() {
      const template = await readFile(path.join(outDir, "index.html"), "utf8");
      for (const page of Object.values(pages)) {
        const dir = path.join(outDir, page.path);
        await mkdir(dir, { recursive: true });
        await writeFile(
          path.join(dir, "index.html"),
          withTitle(template, page.title),
        );
      }
      await writeFile(
        path.join(outDir, "404.html"),
        withTitle(template, notFoundPage.title),
      );
    },
  };
}
