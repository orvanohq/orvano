// Problem answers of the route handlers (spec 0023, AC-11), in spec 0006's shape.

/** A `problem+json` answer that is never cached. */
export function problem(
  status: number,
  code: string,
  title: string,
  detail: string,
  hint: string,
  headers: Readonly<Record<string, string>> = {},
): Response {
  return new Response(
    JSON.stringify({ type: "about:blank", title, status, detail, code, hint }),
    {
      status,
      headers: {
        "Content-Type": "application/problem+json",
        "Cache-Control": "no-store",
        ...headers,
      },
    },
  );
}

/** Whether a request came from a page of this same site (spec 0023, AC-11). */
export function isSameOrigin(headers: Headers): boolean {
  const site = headers.get("sec-fetch-site");
  if (site !== null) {
    return site === "same-origin";
  }
  const origin = headers.get("origin");
  if (origin === null || origin === "null") {
    return false;
  }
  let host: string;
  try {
    host = new URL(origin).host;
  } catch {
    return false;
  }
  const expected =
    headers.get("x-forwarded-host")?.split(",")[0]?.trim() ||
    headers.get("host");
  return expected !== null && host.toLowerCase() === expected.toLowerCase();
}
