"use client";

import { useSearchParams } from "next/navigation";
import { useSyncExternalStore } from "react";

/**
 * The real `ProjectId` text (spec 0005): `prj_`, then 26 lowercase Crockford base32 characters, the first 0 to 7.
 * Project addresses carry the id as `?project=` (spec 0003, Decision).
 */
export const projectIdPattern = /^prj_[0-7][0-9a-hjkmnp-tv-z]{25}$/;

export type ProjectIdState =
  | { status: "loading" }
  | { status: "valid"; id: string }
  | { status: "invalid" };

const noSubscription = () => () => {};

/**
 * Reads the project id from `?project=`. When the parameter appears twice the first one wins.
 * It reports `loading` until the page has hydrated, so the prerendered HTML never shows a project.
 * `useSearchParams` needs a Suspense boundary around the component that calls this.
 */
export function useProjectId(): ProjectIdState {
  const params = useSearchParams();
  const hydrated = useSyncExternalStore(
    noSubscription,
    () => true,
    () => false,
  );

  if (!hydrated) {
    return { status: "loading" };
  }
  const id = params.get("project");
  return id !== null && projectIdPattern.test(id)
    ? { status: "valid", id }
    : { status: "invalid" };
}

/** Builds a project page link that carries the project forward. Every service link goes through this. */
export function projectHref(route: string, id: string): string {
  return `${route}?${new URLSearchParams({ project: id }).toString()}`;
}
