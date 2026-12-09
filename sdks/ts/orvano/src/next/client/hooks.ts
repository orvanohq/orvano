// `useOrvano` and `useSession` (spec 0023, AC-12, AC-13, AC-15).

import { useContext, useSyncExternalStore } from "react";

import type { AnyDatabase, GenericDatabase } from "../../core/db/database.ts";
import { OrvanoError } from "../../core/errors.ts";
import {
  serverSnapshot,
  type BrowserClient,
  type BrowserClientHandle,
  type BrowserSessionState,
} from "./browser-client.ts";
import { OrvanoContext } from "./provider-client.ts";

function useHandle(hook: string): BrowserClientHandle {
  const handle = useContext(OrvanoContext);
  if (handle === null) {
    throw new OrvanoError(
      `${hook}() needs <OrvanoProvider> from orvano/next around the component: put it in the root layout.`,
    );
  }
  return handle;
}

/**
 * The app's browser client: every client service, `session`, and `db` typed by `D` (the `Database` type `orvano
 * types --lang ts` writes; spec 0036). Sign in and sign out run on the server.
 */
export function useOrvano<
  D extends GenericDatabase = AnyDatabase,
>(): BrowserClient<D> {
  return useHandle("useOrvano").client as unknown as BrowserClient<D>;
}

/** The browser's session state; re-renders on every change. `loading` while the page renders on the server. */
export function useSession(): BrowserSessionState {
  const handle = useHandle("useSession");
  return useSyncExternalStore(
    handle.subscribe,
    handle.getSnapshot,
    serverSnapshot,
  );
}
