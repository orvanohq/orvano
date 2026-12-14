import { createBrowserRouter, RouterProvider } from "react-router";

import { basePath } from "./navigation";
import { routes } from "./routes";

/**
 * One browser router for the page load, under `/console` (spec 0074, "Serving and routing"). The basename keeps its
 * trailing slash so a link to `/` writes `/console/`, the Projects page's real address, not `/console`.
 */
const router = createBrowserRouter(routes, { basename: `${basePath}/` });

export function ConsoleRouter() {
  return <RouterProvider router={router} />;
}
