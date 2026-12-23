// @ts-check
import { defineConfig } from "astro/config";
import starlight from "@astrojs/starlight";
import starlightLlmsTxt from "starlight-llms-txt";
import { llmsOptions, site } from "./llms.config.mjs";
import { sidebar } from "./sidebar.mjs";

// The Orvano docs site (spec 0004). Every docs page lives under /docs/; / is the landing page
// (src/pages/index.astro, spec 0100). Expressive Code options live in ec.config.mjs,
// never here: <Code> refuses a config that holds function options, which would break <Sample>.
export default defineConfig({
  site,
  integrations: [
    starlight({
      title: "Orvano",
      favicon: "/favicon.svg",
      social: [
        {
          icon: "github",
          label: "GitHub",
          href: "https://github.com/orvanohq/orvano",
        },
      ],
      // llms.txt, llms-full.txt, llms-small.txt and the per group sets (spec 0085).
      plugins: [starlightLlmsTxt(llmsOptions(sidebar))],
      components: {
        SiteTitle: "./src/components/SiteTitle.astro",
        // The "View as Markdown" link, and the API reference's lower search weight (spec 0099).
        PageTitle: "./src/components/PageTitle.astro",
        MarkdownContent: "./src/components/MarkdownContent.astro",
      },
      // The head link to each page's Markdown (spec 0085).
      routeMiddleware: "./src/routeData.ts",
      customCss: [
        "@fontsource/ibm-plex-sans/latin-400.css",
        "@fontsource/ibm-plex-sans/latin-500.css",
        "@fontsource/ibm-plex-sans/latin-600.css",
        "@fontsource/ibm-plex-mono/latin-400.css",
        "@fontsource/ibm-plex-mono/latin-500.css",
        "@fontsource/ibm-plex-mono/latin-600.css",
        "./src/styles/tokens.css",
        "./src/styles/theme.css",
      ],
      sidebar,
    }),
  ],
});
