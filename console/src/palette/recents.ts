import { useCallback, useSyncExternalStore } from "react";

import { pages } from "@/router/pages";

import type { ResourceKind } from "./actions";

/** One recent item (spec 0088, AC-15): a page or a resource, chosen from the palette. */
export type RecentItem = {
  kind: "page" | ResourceKind;
  /** The page key, or the resource's address value (name, template key, webhook ID). */
  key: string;
  /** The project it belongs to, or null for an instance page. */
  project: string | null;
  /** The text shown when it was chosen. */
  label: string;
  /** A table's database (spec 0094, AC-26), so a recent table never opens the same name in another database. */
  database?: string;
};

/** At most this many are kept; the palette shows the first 5 that fit the address. */
const kept = 20;

const kinds = new Set<RecentItem["kind"]>([
  "page",
  "database",
  "table",
  "bucket",
  "function",
  "site",
  "email_template",
  "webhook",
]);

/** The browser storage key of one account's recents. */
export function recentsKey(account: string): string {
  return `orvano:palette:${account}`;
}

const listeners = new Set<() => void>();
const notify = () => listeners.forEach((listener) => listener());

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

function isRecent(value: unknown): value is RecentItem {
  if (typeof value !== "object" || value === null) {
    return false;
  }
  const item = value as Record<string, unknown>;
  return (
    typeof item.kind === "string" &&
    kinds.has(item.kind as RecentItem["kind"]) &&
    typeof item.key === "string" &&
    (item.project === null || typeof item.project === "string") &&
    typeof item.label === "string" &&
    (item.database === undefined || typeof item.database === "string") &&
    (item.kind !== "page" || item.key in pages)
  );
}

const empty: RecentItem[] = [];
let snapshot: { raw: string | null; items: RecentItem[] } = {
  raw: null,
  items: empty,
};

/** Reads one account's recents; anything it cannot read is dropped silently. */
export function readRecents(account: string): RecentItem[] {
  let raw: string | null = null;
  try {
    raw = window.localStorage.getItem(recentsKey(account));
  } catch {
    return empty;
  }
  if (raw === snapshot.raw) {
    return snapshot.items;
  }
  let items = empty;
  try {
    const parsed: unknown = raw ? JSON.parse(raw) : null;
    if (
      typeof parsed === "object" &&
      parsed !== null &&
      (parsed as { v?: unknown }).v === 1 &&
      Array.isArray((parsed as { recent?: unknown }).recent)
    ) {
      items = (parsed as { recent: unknown[] }).recent.filter(isRecent);
    }
  } catch {
    items = empty;
  }
  snapshot = { raw, items };
  return items;
}

const same = (a: RecentItem, b: RecentItem) =>
  a.kind === b.kind &&
  a.key === b.key &&
  a.project === b.project &&
  a.database === b.database;

/** Puts `item` first in the account's recents, at most {@link kept}. A failed write is ignored. */
export function recordRecent(account: string, item: RecentItem) {
  const next = [item, ...readRecents(account).filter((r) => !same(r, item))];
  try {
    window.localStorage.setItem(
      recentsKey(account),
      JSON.stringify({ v: 1, recent: next.slice(0, kept) }),
    );
  } catch {
    // Private mode or a full quota: recents are a convenience.
  }
  notify();
}

/** Removes the account's recents (a sign out, AC-15). */
export function clearRecents(account: string) {
  try {
    window.localStorage.removeItem(recentsKey(account));
  } catch {
    // Nothing to do.
  }
  notify();
}

/** The account's recents, kept in step with writes from this tab. */
export function useRecents(account: string | null): RecentItem[] {
  const read = useCallback(
    () => (account ? readRecents(account) : empty),
    [account],
  );
  return useSyncExternalStore(subscribe, read);
}
