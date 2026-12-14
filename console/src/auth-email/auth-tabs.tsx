import { usePathname } from "@/router/navigation";

import { authNavItems, normalisePath } from "@/shell/nav";
import { projectHref } from "@/shell/project-id";
import { SectionNav } from "@/components/section-nav";

/**
 * The Auth area's tab strip (spec 0026, AC-17): one link per `authNav` entry, the current one marked with
 * `aria-current` and an underline, so it never shows by colour alone.
 */
/** The Auth area's tab strip (spec 0026, AC-17; spec 0074, AC-25): `SectionNav` over `authNav`. */
export function AuthTabs({ project }: { project: string }) {
  const path = normalisePath(usePathname());
  return (
    <SectionNav
      label="Auth pages"
      items={authNavItems.map((item) => ({
        href: projectHref(item.route, project),
        label: item.label,
        current: item.route === path ? "page" : false,
      }))}
    />
  );
}
