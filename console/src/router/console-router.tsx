import { createBrowserRouter, RouterProvider } from "react-router";

import { basePath, publishAddress } from "./navigation";
import { routes } from "./routes";

/**
 * One browser router for the page load, under `/console` (spec 0074, "Serving and routing"). The basename keeps its
 * trailing slash so a link to `/` writes `/console/`, the Projects page's real address, not `/console`.
 */
const router = createBrowserRouter(routes, { basename: `${basePath}/` });
publishAddress(router.state.location);
// Every move, as the router makes it: a render that never commits (overtaken by Back) still counts (spec 0088, AC-13).
router.subscribe((state) => publishAddress(state.location));

export function ConsoleRouter() {
  return <RouterProvider router={router} />;
}
