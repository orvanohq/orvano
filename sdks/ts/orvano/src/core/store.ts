// Where a user client keeps its session (spec 0019, AC-12).

import { browserGlobals, isBrowserPage } from "./runtime.ts";

/**
 * Where the session lives between page loads: `localStorage`, React Native's `AsyncStorage`, or your own secure store.
 * Each method may answer a value or a promise.
 */
export type SessionStore = {
  getItem(key: string): string | null | Promise<string | null>;
  setItem(key: string, value: string): void | Promise<void>;
  removeItem(key: string): void | Promise<void>;
};

/** A store that lives only as long as the client. */
export function memoryStore(): SessionStore {
  const items = new Map<string, string>();
  return {
    getItem: (key) => items.get(key) ?? null,
    setItem: (key, value) => {
      items.set(key, value);
    },
    removeItem: (key) => {
      items.delete(key);
    },
  };
}

/** The store a client uses with no `storage` option: `localStorage` in a browser page where it works, else memory. */
export function defaultStore(): {
  store: SessionStore;
  isLocalStorage: boolean;
} {
  if (isBrowserPage()) {
    try {
      // Where the browser blocks site data, reading the property already throws.
      const local = browserGlobals().localStorage as SessionStore | undefined;
      if (local !== undefined) {
        const probe = "orvano.probe";
        void local.setItem(probe, "1");
        void local.removeItem(probe);
        return { store: local, isLocalStorage: true };
      }
    } catch {
      // Private mode or blocked storage: fall back to memory.
    }
  }

  return { store: memoryStore(), isLocalStorage: false };
}

/** The store key of a project's session. */
export function storeKey(project: string): string {
  return `orvano.session.${project}`;
}
