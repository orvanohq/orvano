"use client";

import { useRef } from "react";

/**
 * Focus for a dialog opened from state (WCAG 2.4.3): `remember` the button that opened it, and pass `restore` to the
 * dialog's `onCloseAutoFocus`, which focuses that button again, or `fallback` when the change took it away.
 */
export function useReturnFocus(fallback?: () => HTMLElement | null) {
  const opener = useRef<HTMLElement | null>(null);
  return {
    remember(element: HTMLElement | null) {
      opener.current = element;
    },
    restore(event: Event) {
      event.preventDefault();
      const button = opener.current;
      opener.current = null;
      (button?.isConnected ? button : fallback?.())?.focus();
    },
  };
}
