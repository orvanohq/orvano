"use client";

import { useSyncExternalStore } from "react";

/** Where the List or Grid choice is kept, per browser (spec 0052, AC-10). */
export const viewKey = "orvano.console.storage.view";

export type FilesView = "list" | "grid";

const listeners = new Set<() => void>();

function read(): FilesView {
  try {
    return window.localStorage.getItem(viewKey) === "grid" ? "grid" : "list";
  } catch {
    return "list";
  }
}

/** The view, List by default. */
export function useFilesView(): [FilesView, (view: FilesView) => void] {
  const view = useSyncExternalStore(
    (listener) => {
      listeners.add(listener);
      window.addEventListener("storage", listener);
      return () => {
        listeners.delete(listener);
        window.removeEventListener("storage", listener);
      };
    },
    read,
    () => "list" as const,
  );
  const set = (next: FilesView) => {
    try {
      window.localStorage.setItem(viewKey, next);
    } catch {
      // A browser that keeps nothing still switches for this page.
    }
    listeners.forEach((l) => l());
  };
  return [view, set];
}
