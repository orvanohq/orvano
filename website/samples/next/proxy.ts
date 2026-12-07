// proxy.ts, at the root of your app (beside app/).
import type { NextRequest } from "next/server";
import { orvanoProxy } from "orvano/next/proxy";

// Refreshes the session cookies before a page renders.
export function proxy(request: NextRequest) {
  return orvanoProxy(request);
}

// Every path but Next's assets and files with an extension. Keep it a literal: Next reads it at build time.
export const config = {
  matcher: [
    "/((?!_next/static|_next/image|favicon\\.ico|.*\\.[A-Za-z0-9]+$).*)",
  ],
};
