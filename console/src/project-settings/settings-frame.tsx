import type { ReactNode } from "react";

import { hasRole, useRole } from "@/auth/roles";
import { cn } from "@/lib/utils";
import { Link, usePathname } from "@/router/navigation";
import { normalisePath, settingsNavItems } from "@/shell/nav";
import { useGuardedProjectId } from "@/shell/project-guard";
import { projectHref } from "@/shell/project-id";
import { SecondaryPanel } from "@/shell/secondary-panel";

import { SectionIsPageContext } from "./settings-section";

/** The project Settings area's frame (spec 0074, AC-23): the Settings panel, then the section's page. */
export function SettingsFrame({ children }: { children: ReactNode }) {
  const path = normalisePath(usePathname());
  const current = settingsNavItems.find((item) => item.route === path);
  return (
    <div className="flex min-w-0 flex-col gap-4">
      <SecondaryPanel
        noun="Settings"
        plural="Settings"
        current={current?.label ?? null}
      >
        <SettingsPanel />
      </SecondaryPanel>
      <SectionIsPageContext value={true}>{children}</SectionIsPageContext>
    </div>
  );
}

/** One link per Settings page, in order; Delete project for admins only, once the role is known. */
function SettingsPanel() {
  const project = useGuardedProjectId();
  const path = normalisePath(usePathname());
  const role = useRole();
  const items = settingsNavItems.filter(
    (item) => !item.minRole || hasRole(role, item.minRole),
  );
  return (
    <nav aria-label="Settings" className="flex flex-col gap-1 px-2 py-4">
      <h2 className="flex h-8 items-center px-2 text-caption font-medium text-ink-muted">
        Settings
      </h2>
      <ul className="flex flex-col gap-0.5">
        {items.map((item) => {
          const isCurrent = item.route === path;
          return (
            <li key={item.route}>
              <Link
                href={projectHref(item.route, project)}
                aria-current={isCurrent ? "page" : undefined}
                className={cn(
                  "flex h-8 items-center rounded-md px-2 text-body outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-inset",
                  isCurrent
                    ? "bg-brand-subtle text-brand-ink"
                    : "text-ink hover:bg-surface",
                )}
              >
                {item.label}
              </Link>
            </li>
          );
        })}
      </ul>
    </nav>
  );
}
