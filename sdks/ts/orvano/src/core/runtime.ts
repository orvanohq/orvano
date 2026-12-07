// Feature checks for the runtimes the package supports: browsers, React Native, Node, Bun, Deno and edge workers.
// Only `globalThis` lookups, so the same file loads everywhere.

type BrowserGlobals = {
  window?: unknown;
  document?: unknown;
  navigator?: { product?: unknown; locks?: unknown };
  location?: { href?: unknown };
  history?: { state?: unknown; replaceState?: unknown };
  localStorage?: unknown;
  addEventListener?: unknown;
  removeEventListener?: unknown;
};

/** The browser globals the SDK may use, all optional. */
export function browserGlobals(): BrowserGlobals {
  return globalThis as BrowserGlobals;
}

/** Whether the code runs in a browser page (a `window` and a `document`; jsdom counts too). */
export function isBrowserPage(): boolean {
  const g = browserGlobals();
  return (
    typeof g.window === "object" &&
    g.window !== null &&
    typeof g.document === "object" &&
    g.document !== null
  );
}

/** Whether the code runs in a React Native app. */
export function isReactNative(): boolean {
  return browserGlobals().navigator?.product === "ReactNative";
}

/** Whether the code runs where a user holds the device: a browser page or a React Native app. */
export function isAppRuntime(): boolean {
  return isBrowserPage() || isReactNative();
}

/** A fresh UUID v4 for an idempotency key. */
export function randomId(): string {
  const c = (globalThis as { crypto?: Partial<Crypto> }).crypto;
  if (typeof c?.randomUUID === "function") {
    return c.randomUUID();
  }

  if (typeof c?.getRandomValues === "function") {
    const bytes = c.getRandomValues(new Uint8Array(16));
    bytes[6] = (bytes[6]! & 0x0f) | 0x40;
    bytes[8] = (bytes[8]! & 0x3f) | 0x80;
    const hex = Array.from(bytes, (b) => b.toString(16).padStart(2, "0")).join(
      "",
    );
    return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
  }

  throw new TypeError(
    "The Orvano SDK needs crypto.randomUUID or crypto.getRandomValues. In React Native, import react-native-get-random-values first.",
  );
}
