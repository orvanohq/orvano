import tailwindcss from "@tailwindcss/vite";
import react from "@vitejs/plugin-react";
import { fileURLToPath } from "node:url";
import { defineConfig, type ProxyOptions } from "vite";

import { pagesPlugin } from "./scripts/pages-plugin.ts";

/**
 * The console's build and dev server (spec 0074). `vite build` writes `out/` for `orvano` to serve at `/console`
 * (spec 0003): hashed files under `out/assets/` and one `index.html` per page from the page plugin. `vite` serves the
 * console on `PORT` (5173 when unset) and, when the AppHost sets `ORVANO_API_URL`, proxies the API's paths to it, so
 * the browser sees one origin and the session cookie and the CSRF check work as they do behind Caddy (spec 0010).
 */
export default defineConfig(() => {
  const api = process.env.ORVANO_API_URL?.replace(/\/+$/, "");
  const proxy: Record<string, ProxyOptions> | undefined = api
    ? Object.fromEntries(
        ["/v1", "/mcp", "/oauth", "/.well-known"].map((prefix) => [
          prefix,
          // The API sees the dev server's host and the browser's Origin, which the AppHost allows.
          { target: api, changeOrigin: false, ws: prefix === "/v1" },
        ]),
      )
    : undefined;

  return {
    base: "/console/",
    plugins: [react(), tailwindcss(), pagesPlugin()],
    resolve: {
      alias: { "@": fileURLToPath(new URL("./src", import.meta.url)) },
    },
    build: {
      outDir: "out",
      emptyOutDir: true,
      // The main chunk is what every page shares: React, the router, the SDK, TanStack Query and the form libraries.
      chunkSizeWarningLimit: 1000,
    },
    server: {
      port: Number(process.env.PORT ?? 5173),
      strictPort: true,
      // The AppHost reaches the dev server under any local name.
      allowedHosts: true as const,
      proxy,
    },
  };
});
