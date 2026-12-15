import type { ReactNode } from "react";

import { hasRole, useRole } from "@/auth/roles";
import { usePaletteDialog } from "@/palette/intent";
import { useSearchParams } from "@/router/navigation";
import { useGuardedProjectId } from "@/shell/project-guard";
import { SecondaryPanel } from "@/shell/secondary-panel";

import { NewSiteDialog } from "./new-site-dialog";
import { SitePanel } from "./site-panel";

/** The Sites area's frame (spec 0090, AC-1): the Sites panel (the shell's panel column, spec 0074), then the page. */
export function SitesFrame({ children }: { children: ReactNode }) {
  const project = useGuardedProjectId();
  const site = useSearchParams().get("site");
  return (
    <div className="flex min-w-0 flex-col gap-4">
      <SecondaryPanel noun="Site" plural="Sites" current={site}>
        <SitePanel project={project} />
      </SecondaryPanel>
      {children}
      <PaletteNewSite project={project} />
    </div>
  );
}

/**
 * The command palette's New site (spec 0090, AC-14): its own copy of the dialog, since the panel's is not mounted while
 * its sheet is closed below 1024px. Focus goes back to the panel's New site button when it is on screen.
 */
function PaletteNewSite({ project }: { project: string }) {
  const canChange = hasRole(useRole(), "developer");
  const dialog = usePaletteDialog("sites.new", canChange);
  return canChange ? (
    <NewSiteDialog
      project={project}
      open={dialog.open}
      onOpenChange={dialog.setOpen}
      opener={dialog.opener}
    />
  ) : null;
}
