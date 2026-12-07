// Naming the end user's address to Orvano (spec 0026, AC-16): a forwarding key, a key holding only
// `auth.forward_client_ip`, vouches for the address the app read from its own request.

/** The request headers the helpers read an address from. Next's `headers()`, a `Headers`, or a test's. */
export type HeaderSource = { get(name: string): string | null };

/** Picks the end user's address from the request headers; `null` or `undefined` sends none. */
export type ClientIpOption = (
  headers: HeaderSource,
) => string | null | undefined;

/** The forwarding settings, checked. */
export type Forwarding = {
  /** The forwarding key, or `null` when forwarding is off. */
  readonly key: string | null;
  readonly clientIp: ClientIpOption | undefined;
  readonly trustedProxyHops: number;
};

/** The two headers Orvano reads. */
export const forwardingKeyHeader = "Orvano-Forwarding-Key";
export const clientIpHeader = "Orvano-Client-Ip";

const keyPattern = /^ork_[0-9a-hjkmnp-tv-z]{48}$/;
const ipv4Pattern =
  /^(25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(\.(25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3}$/;
const ipv6Pattern = /^[0-9a-fA-F:.]{2,45}$/;

/** Checks the forwarding key. Its value never appears in an error. */
export function checkForwardingKey(key: unknown): string | null {
  if (key === undefined || key === null || key === "") {
    return null;
  }
  if (typeof key !== "string" || !keyPattern.test(key)) {
    throw new TypeError(
      "The forwardingKey option (or ORVANO_FORWARDING_KEY) is not an Orvano server key (ork_ and 48 characters).",
    );
  }
  return key;
}

/** Checks `trustedProxyHops`: a whole number from 1 to 10, default 1. */
export function checkTrustedProxyHops(hops: unknown): number {
  if (hops === undefined) {
    return 1;
  }
  if (
    typeof hops !== "number" ||
    !Number.isInteger(hops) ||
    hops < 1 ||
    hops > 10
  ) {
    throw new TypeError(
      "The trustedProxyHops option must be a whole number from 1 to 10.",
    );
  }
  return hops;
}

/** Checks `clientIp`: a function, or unset. */
export function checkClientIp(clientIp: unknown): ClientIpOption | undefined {
  if (clientIp === undefined) {
    return undefined;
  }
  if (typeof clientIp !== "function") {
    throw new TypeError(
      "The clientIp option must be a function that reads the request headers.",
    );
  }
  return clientIp as ClientIpOption;
}

/**
 * One IPv4 or IPv6 address from a header value, its port and brackets taken off (`[2001:db8::1]:443`,
 * `203.0.113.7:51000`), or `null` when the value is not an address.
 */
export function normalizeAddress(
  value: string | null | undefined,
): string | null {
  if (typeof value !== "string") {
    return null;
  }
  let text = value.trim();
  const bracketed = /^\[([^\]]+)\](?::\d{1,5})?$/.exec(text);
  if (bracketed?.[1] !== undefined) {
    text = bracketed[1];
  } else if (/^[\d.]+:\d{1,5}$/.test(text)) {
    text = text.slice(0, text.indexOf(":"));
  }
  if (ipv4Pattern.test(text)) {
    return text;
  }
  return text.includes(":") && ipv6Pattern.test(text) ? text : null;
}

/**
 * The end user's address: the `clientIp` option when given; else the `trustedProxyHops`th `X-Forwarded-For` value
 * counted from the right (none when there are fewer values); else `X-Real-Ip`.
 */
export function clientAddress(
  forwarding: Forwarding,
  headers: HeaderSource,
): string | null {
  if (forwarding.clientIp !== undefined) {
    return normalizeAddress(forwarding.clientIp(headers));
  }
  const forwardedFor = headers.get("x-forwarded-for");
  if (forwardedFor !== null && forwardedFor.trim() !== "") {
    const values = forwardedFor
      .split(",")
      .map((v) => v.trim())
      .filter((v) => v !== "");
    return values.length < forwarding.trustedProxyHops
      ? null
      : normalizeAddress(values[values.length - forwarding.trustedProxyHops]);
  }
  return normalizeAddress(headers.get("x-real-ip"));
}

/** The two forwarding headers for a call made for this request, or none when forwarding is off or no address is known. */
export function forwardingHeaders(
  forwarding: Forwarding,
  headers: HeaderSource | null,
): Record<string, string> {
  if (forwarding.key === null || headers === null) {
    return {};
  }
  const address = clientAddress(forwarding, headers);
  return address === null
    ? {}
    : { [forwardingKeyHeader]: forwarding.key, [clientIpHeader]: address };
}
