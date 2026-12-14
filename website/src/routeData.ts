/**
 * Starlight route middleware (spec 0085, AC-7): every docs page's head links to the page as Markdown, so an agent
 * that reads the HTML finds /docs/start/mcp.md beside /docs/start/mcp/. The 404 page has no Markdown twin.
 */
import { defineRouteMiddleware } from "@astrojs/starlight/route-data";

export const onRequest = defineRouteMiddleware((context) => {
  const route = context.locals.starlightRoute;
  const { id } = route;
  if (id !== "docs" && !id.startsWith("docs/")) return;
  route.head.push({
    tag: "link",
    attrs: { rel: "alternate", type: "text/markdown", href: `/${id}.md` },
  });
});
