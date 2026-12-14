import type { NextRequest } from "next/server";
import { orvanoProxy } from "orvano/next/proxy";

// Refreshes the session cookies before a page renders.
export function proxy(request: NextRequest) {
  return orvanoProxy(request);
}

export const config = {
  matcher: [
    "/((?!_next/static|_next/image|favicon\\.ico|.*\\.[A-Za-z0-9]+$).*)",
  ],
};
