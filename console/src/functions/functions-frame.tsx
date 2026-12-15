import type { ReactNode } from "react";

import { useSearchParams } from "@/router/navigation";
import { useGuardedProjectId } from "@/shell/project-guard";
import { SecondaryPanel } from "@/shell/secondary-panel";
import { hasRole, useRole } from "@/auth/roles";
import { usePaletteDialog } from "@/palette/intent";

import { FunctionPanel } from "./function-panel";
import { NewFunctionDialog } from "./new-function-dialog";

/** The Functions area's frame (spec 0068, AC-1): the Functions panel (the shell's panel column, spec 0074), then the page. */
export function FunctionsFrame({ children }: { children: ReactNode }) {
  const project = useGuardedProjectId();
  const fn = useSearchParams().get("function");
  return (
    <div className="flex min-w-0 flex-col gap-4">
      <SecondaryPanel noun="Function" plural="Functions" current={fn}>
        <FunctionPanel project={project} />
      </SecondaryPanel>
      {children}
      <PaletteNewFunction project={project} />
    </div>
  );
}

/**
 * The command palette's New function (spec 0088): its own copy of the dialog, since the panel's is not mounted while
 * its sheet is closed below 1024px. Focus goes back to the panel's New function button when it is on screen.
 */
function PaletteNewFunction({ project }: { project: string }) {
  const canChange = hasRole(useRole(), "developer");
  const dialog = usePaletteDialog("functions.new", canChange);
  return canChange ? (
    <NewFunctionDialog
      project={project}
      open={dialog.open}
      onOpenChange={dialog.setOpen}
      opener={dialog.opener}
    />
  ) : null;
}
