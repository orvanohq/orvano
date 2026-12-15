import type { PageArea } from "@/router/pages";
import { useSearchParams } from "@/router/navigation";

import { serviceNav } from "./nav";

/**
 * The real `ProjectId` text (spec 0005): `prj_`, then 26 lowercase Crockford base32 characters, the first 0 to 7.
 * Project addresses carry the id as `?project=` (spec 0003, Decision).
 */
export const projectIdPattern = /^prj_[0-7][0-9a-hjkmnp-tv-z]{25}$/;

export type ProjectIdState =
  { status: "valid"; id: string } | { status: "invalid" };

/**
 * Reads the project id from `?project=`. When the parameter appears twice the first one wins.
 * The console renders only in the browser (spec 0074), so the answer is known on the first render.
 */
export function useProjectId(): ProjectIdState {
  const params = useSearchParams();
  const id = params.get("project");
  return id !== null && projectIdPattern.test(id)
    ? { status: "valid", id }
    : { status: "invalid" };
}

/** Builds a project page link that carries the project forward. Every service link goes through this. */
export function projectHref(route: string, id: string): string {
  return `${route}?${new URLSearchParams({ project: id }).toString()}`;
}

/**
 * Where a project switch lands (spec 0074, AC-20; spec 0088, AC-7): the rail route of the area you are in, in the other
 * project, with no other parameter; from a page with no area (an instance page) the project's Overview.
 */
export function switchHref(area: PageArea | undefined, id: string): string {
  return projectHref(serviceNav[area ?? "overview"].route, id);
}
