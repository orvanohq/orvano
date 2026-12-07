// proxy.ts with your own routing: build the response from the headers the proxy hands you.
import { NextResponse, type NextRequest } from "next/server";
import { orvanoProxy } from "orvano/next/proxy";

export function proxy(request: NextRequest) {
  return orvanoProxy(request, {
    respond: (requestHeaders) => {
      if (request.nextUrl.pathname === "/old-account") {
        return NextResponse.redirect(new URL("/account", request.url));
      }
      // Pass requestHeaders on, so this request's pages read the refreshed cookies.
      return NextResponse.next({ request: { headers: requestHeaders } });
    },
  });
}

export const config = {
  matcher: [
    "/((?!_next/static|_next/image|favicon\\.ico|.*\\.[A-Za-z0-9]+$).*)",
  ],
};
