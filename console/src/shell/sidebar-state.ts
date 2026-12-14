import { useCallback, useEffect, useSyncExternalStore } from "react";

import { breakpoints, useMinWidth } from "@/lib/media";

/** The two page kinds (spec 0074, AC-14): a panel page sits beside a secondary panel, a plain page does not. */
export type PageKind = "plain" | "panel";

/** How the docked sidebar shows: labelled, the icon rail, or not at all (below 768px). */
export type Docked = "expanded" | "collapsed" | "hidden";

type Choice = "expanded" | "collapsed";
type Stored = Partial<Record<PageKind, Choice>>;

/** The one browser storage key this feature adds (spec 0074, AC-16). It holds no data from the server. */
export const sidebarStorageKey = "orvano:sidebar";

const defaults: Record<PageKind, Choice> = {
  plain: "expanded",
  panel: "collapsed",
};

const listeners = new Set<() => void>();
const notify = () => listeners.forEach((listener) => listener());

/**
 * The sheet that carries the labelled list below 1280px, open or closed. It lives here and not in a component, so the
 * toggle, the shortcut and the sheet read one value.
 */
let sheetOpen = false;

/**
 * True for 200ms after a toggle at 1280px and wider, the only time the width animates (spec 0074, AC-17): a move to the
 * other page kind, a resize and the first paint apply at once.
 */
let animating = false;
let animationTimer: ReturnType<typeof setTimeout> | undefined;

function startAnimation() {
  animating = true;
  clearTimeout(animationTimer);
  animationTimer = setTimeout(() => {
    animating = false;
    notify();
  }, 200);
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  const onStorage = (event: StorageEvent) => {
    if (event.key === sidebarStorageKey) {
      listener();
    }
  };
  window.addEventListener("storage", onStorage);
  return () => {
    listeners.delete(listener);
    window.removeEventListener("storage", onStorage);
  };
}

/** The stored text as is, so `useSyncExternalStore` compares strings and never loops. */
function readRaw(): string | null {
  try {
    return window.localStorage.getItem(sidebarStorageKey);
  } catch {
    return null;
  }
}

/** A value that does not parse is `{}`, and a field with an unknown value is that kind's default (spec 0074, "Transitions"). */
function parse(raw: string | null): Stored {
  if (!raw) {
    return {};
  }
  try {
    const value: unknown = JSON.parse(raw);
    if (typeof value !== "object" || value === null || Array.isArray(value)) {
      return {};
    }
    const stored: Stored = {};
    for (const kind of ["plain", "panel"] as const) {
      const field = (value as Record<string, unknown>)[kind];
      if (field === "expanded" || field === "collapsed") {
        stored[kind] = field;
      }
    }
    return stored;
  } catch {
    return {};
  }
}

function write(kind: PageKind, choice: Choice) {
  const next = { ...parse(readRaw()), [kind]: choice };
  try {
    window.localStorage.setItem(sidebarStorageKey, JSON.stringify(next));
  } catch {
    // Storage may be off (a private window); the choice then lasts until the page reloads only through the store.
  }
  notify();
}

export function setSheetOpen(open: boolean) {
  if (sheetOpen !== open) {
    sheetOpen = open;
    notify();
  }
}

/**
 * The main sidebar's state for the page kind (spec 0074, AC-14 to AC-17): from 1280px the stored choice for the kind or
 * its default; from 768px the icon rail with the labelled list in a sheet; below 768px hidden with the drawer. A
 * toggle at 1280px and wider flips and stores the kind's choice; below it opens or closes the sheet and stores nothing.
 */
export function useSidebarState(kind: PageKind) {
  const wide = useMinWidth(breakpoints.expanded);
  const docks = useMinWidth(breakpoints.sidebar);
  const raw = useSyncExternalStore(subscribe, readRaw);
  const open = useSyncExternalStore(subscribe, () => sheetOpen);
  const isAnimating = useSyncExternalStore(subscribe, () => animating);
  const choice = parse(raw)[kind] ?? defaults[kind];

  // Crossing to 1280px or wider closes the sheet: the labelled list is docked there (AC-16).
  useEffect(() => {
    if (wide) {
      setSheetOpen(false);
    }
  }, [wide]);

  const docked: Docked = !docks ? "hidden" : wide ? choice : "collapsed";

  const toggle = useCallback(() => {
    if (wide) {
      startAnimation();
      write(kind, choice === "expanded" ? "collapsed" : "expanded");
    } else {
      setSheetOpen(!sheetOpen);
    }
  }, [wide, kind, choice]);

  return {
    /** At 1280px and wider the toggle changes the docked sidebar; below it, the sheet. */
    wide,
    docked,
    sheetOpen: !wide && open,
    animating: wide && isAnimating,
    toggle,
  };
}
