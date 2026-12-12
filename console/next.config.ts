import type { NextConfig } from "next";
import { PHASE_DEVELOPMENT_SERVER } from "next/constants";

// The console is a static export served by orvano at /console.
// It talks to Orvano only through the public API (a small typed client now, the TypeScript SDK at feature 21).
const shared: NextConfig = {
  basePath: "/console",
  // The SDK packages export their TypeScript source (spec 0015, "Console").
  transpilePackages: ["orvano", "@orvano/management"],
  // Every page exports as <route>/index.html, so the host's static file rules serve it (spec 0003).
  trailingSlash: true,
  images: { unoptimized: true },
  turbopack: {
    rules: {
      "*.css": {
        loaders: ["@tailwindcss/turbopack"],
        as: "*.css",
      },
    },
  },
};

/**
 * `next build` writes the static export. `next dev` serves the console on its own port, so it proxies `/v1` (and, from
 * spec 0063, `/mcp`, `/oauth/` and `/.well-known/`) to the
 * API the AppHost names in `ORVANO_API_URL` (spec 0010, "Dev proxy"): the browser then sees one origin, and the
 * session cookie and the CSRF check work as they do behind Caddy. Static exports cannot rewrite, so the rewrite
 * exists only in development.
 */
export default function config(phase: string): NextConfig {
  if (phase !== PHASE_DEVELOPMENT_SERVER) {
    return { ...shared, output: "export" };
  }

  const api = process.env.ORVANO_API_URL?.replace(/\/+$/, "");
  return {
    ...shared,
    // trailingSlash would answer /v1/setup with a 308 to /v1/setup/ before the rewrite runs. The dev server has no
    // export to match, so its page redirect goes too.
    skipTrailingSlashRedirect: true,
    async rewrites() {
      // Spec 0063: the MCP server and its OAuth routes too, so the AppHost's public URL serves the whole sign in.
      return api
        ? ["/v1", "/mcp", "/oauth", "/.well-known"].map((prefix) => ({
            source: `${prefix}/:path*`,
            destination: `${api}${prefix}/:path*`,
            basePath: false as const,
          }))
        : [];
    },
  };
}
