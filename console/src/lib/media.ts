import { useSyncExternalStore } from "react";

/**
 * Whether the window is at least `px` wide, read from `matchMedia` and kept current. The console renders only in the
 * browser, so the first render already has the right answer and nothing shifts after it (spec 0074, AC-14 and AC-21).
 */
export function useMinWidth(px: number): boolean {
  const query = `(min-width: ${px}px)`;
  return useSyncExternalStore(
    (onChange) => {
      const list = window.matchMedia(query);
      list.addEventListener("change", onChange);
      return () => list.removeEventListener("change", onChange);
    },
    () => window.matchMedia(query).matches,
  );
}

/** The widths the shell changes at (spec 0074): the docked sidebar, the secondary panel column and the labelled sidebar. */
export const breakpoints = {
  small: 640,
  sidebar: 768,
  panel: 1024,
  expanded: 1280,
} as const;
