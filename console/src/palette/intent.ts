import { useEffect, useRef, useState, useSyncExternalStore } from "react";

import { useSearchParams } from "@/router/navigation";

import type { PaletteActionId } from "./actions";

/**
 * A page action the palette asked for (spec 0088, AC-13): the page that owns it opens its own dialog once it has
 * mounted. Kept in memory only, never in the address, so a link or a reload can never open a dialog.
 */
export type Intent = {
  action: PaletteActionId;
  /** The project the action was chosen in, or null for an instance action. */
  project: string | null;
  /** The resource the action acts on (a table, bucket or function name, a template key, a webhook ID), or null. */
  target: string | null;
  /** The address the palette moved to for it (without `/console`), so a later move elsewhere drops it. */
  href: string;
  /** When it was chosen (`Date.now()`). */
  at: number;
  /** Whether the address has shown `href` since the intent was made. */
  arrived: boolean;
};

/** An arrived intent older than this is dropped, never run (AC-13). */
export const intentLifetime = 10_000;

/** An intent that has not arrived after this long is dropped (a leave guard's Cancel kept the address). */
export const arrivalLimit = 60_000;

/** What the palette needs to say when an intent ends unrun; set by the palette (its announcer and the action text). */
let onExpired: (intent: Intent) => void = () => {};

/** The palette registers what to say when an arrived intent expires unrun (AC-13). */
export function setIntentExpiredHandler(handler: (intent: Intent) => void) {
  onExpired = handler;
}

let pending: Intent | null = null;
/** The address the pending intent was made on, which does not drop it before arrival. */
let origin: string | null = null;
let timer: number | undefined;
const listeners = new Set<() => void>();
const notify = () => listeners.forEach((listener) => listener());

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

function clear() {
  window.clearTimeout(timer);
  timer = undefined;
  origin = null;
  pending = null;
  notify();
}

/**
 * Records a page action for its page to run, made on the address `from` (path and query without `/console`). A newer
 * intent replaces an older one. Call `followIntent` with the current address right after, in case it already shows
 * `href`.
 */
export function requestIntent(
  intent: Omit<Intent, "at" | "arrived">,
  from: string,
) {
  window.clearTimeout(timer);
  const made: Intent = { ...intent, at: Date.now(), arrived: false };
  pending = made;
  origin = from;
  timer = window.setTimeout(() => {
    if (pending === made) {
      clear();
    }
  }, arrivalLimit);
  notify();
}

/**
 * Follows the address for the pending intent (AC-13): the first address that shows its page marks it arrived and
 * starts its 10 seconds; after that any address that does not show it drops it. Before arrival an address that is
 * neither the one it was made on nor its page drops it. `location` is the path and query without `/console`.
 */
export function followIntent(location: string) {
  const intent = pending;
  if (!intent) {
    return;
  }
  if (sameAddress(location, intent.href)) {
    if (!intent.arrived) {
      window.clearTimeout(timer);
      const arrived: Intent = { ...intent, arrived: true, at: Date.now() };
      pending = arrived;
      timer = window.setTimeout(() => {
        if (pending === arrived) {
          clear();
          onExpired(arrived);
        }
      }, intentLifetime);
      notify();
    }
    return;
  }
  if (intent.arrived || origin === null || !sameAddress(location, origin)) {
    clear();
  }
}

/**
 * Whether `location` shows the page `href` names: the same path, and every parameter of `href` with the same value.
 * A page may add parameters of its own (a filter, a sheet) and still be the intent's page.
 */
export function sameAddress(location: string, href: string): boolean {
  const at = new URL(location, "http://console");
  const want = new URL(href, "http://console");
  const slash = (path: string) => (path.endsWith("/") ? path : `${path}/`);
  if (slash(at.pathname) !== slash(want.pathname)) {
    return false;
  }
  for (const [name, value] of want.searchParams) {
    if (at.searchParams.get(name) !== value) {
      return false;
    }
  }
  return true;
}

/** Drops the pending intent, if any. */
export function dropIntent() {
  if (pending) {
    clear();
  }
}

/** The pending intent, read outside React (the palette's own checks and tests). */
export function pendingIntent(): Intent | null {
  return pending;
}

/** Whether the pending intent is `action` for this project and target, still fresh, and on its page. */
function due(
  intent: Intent | null,
  action: PaletteActionId,
  project: string | null,
  target: string | null,
): intent is Intent {
  return (
    intent !== null &&
    intent.action === action &&
    intent.arrived &&
    Date.now() - intent.at <= intentLifetime &&
    intent.project === project &&
    (target === anyTarget || intent.target === target)
  );
}

/** A component that takes its target from the intent itself (the Webhooks list) passes this as `target`. */
export const anyTarget = "any";

export type PaletteActionOptions = {
  /** The component's own role gate (`canChange`, `isAdmin`): a false gate drops the intent. */
  enabled: boolean;
  /** True once what the dialog needs has loaded (the table found, the bucket read). Default true. */
  ready?: boolean;
  /**
   * The resource this component shows (the `?table=` it renders), for target actions, or {@link anyTarget} to take
   * the intent's own target as `run`'s argument. Default none.
   */
  target?: string | null;
};

/** What the palette says when a component's own role gate refuses an intent; set by the palette. */
let onRefused: (action: PaletteActionId) => void = () => {};

/** The palette registers what to say when a role gate refuses an intent (AC-13). */
export function setIntentRefusedHandler(
  handler: (action: PaletteActionId) => void,
) {
  onRefused = handler;
}

/**
 * Runs `run` once when the palette asked for `action` in this project (from `?project=`, none on instance pages) and
 * for this component's target (AC-13). `run` is the same function the component's own button calls; it gets the
 * intent's target (null when it has none).
 */
export function usePaletteAction(
  action: PaletteActionId,
  run: (target: string | null) => void,
  { enabled, ready = true, target = null }: PaletteActionOptions,
) {
  const intent = useSyncExternalStore(subscribe, () => pending);
  const project = useSearchParams().get("project");
  const latest = useRef(run);
  useEffect(() => {
    latest.current = run;
  });

  useEffect(() => {
    // Read the store again, not the render's snapshot: StrictMode runs this effect twice on a fresh mount, and the
    // second run must find the intent already taken.
    const live = pending;
    if (live !== intent || !ready || !due(live, action, project, target)) {
      return;
    }
    clear();
    if (!enabled) {
      onRefused(action);
      return;
    }
    latest.current(live.target);
  }, [intent, action, project, target, enabled, ready]);
}

/**
 * Where a dialog the palette opened gives focus back (AC-13): the page's own button for the action when it is on screen
 * (marked `data-palette-opener` with the action's ID), else the page's `h1`.
 */
export function paletteOpener(action: PaletteActionId): HTMLElement | null {
  return (
    document.querySelector<HTMLElement>(`[data-palette-opener~="${action}"]`) ??
    document.querySelector<HTMLElement>("main#main h1")
  );
}

/**
 * A dialog of its own for an action whose page has no always mounted button (New table, New bucket, New function: the
 * area frame renders a second copy beside the panel's, AC-13). Opens on the action's intent.
 */
export function usePaletteDialog(action: PaletteActionId, enabled: boolean) {
  const [open, setOpen] = useState(false);
  const opener = useRef<HTMLElement | null>(null);
  usePaletteAction(
    action,
    () => {
      opener.current = paletteOpener(action);
      setOpen(true);
    },
    { enabled },
  );
  return { open, setOpen, opener };
}
