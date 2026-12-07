import type { NextRequest } from "next/server";
import { orvanoProxy } from "orvano/next/proxy";

// Refreshes the session cookies before a page renders.
export function proxy(request: NextRequest) {
  return orvanoProxy(request);
}

// Every path but Next's assets and files with an extension. Next reads this at build time, so it must be a literal.
export const config = {
  matcher: [
    "/((?!_next/static|_next/image|favicon\\.ico|.*\\.[A-Za-z0-9]+$).*)",
  ],
};
