import type { ReactNode } from "react";

import { useSearchParams } from "@/router/navigation";
import { useGuardedProjectId } from "@/shell/project-guard";
import { SecondaryPanel } from "@/shell/secondary-panel";
import { hasRole, useRole } from "@/auth/roles";
import { usePaletteDialog } from "@/palette/intent";

import { BucketPanel } from "./bucket-panel";
import { NewBucketDialog } from "./new-bucket-dialog";

/** The Storage area's frame (spec 0052, AC-7): the Buckets panel (the shell's panel column, spec 0074), then the page. */
export function StorageFrame({ children }: { children: ReactNode }) {
  const project = useGuardedProjectId();
  const bucket = useSearchParams().get("bucket");
  return (
    <div className="flex min-w-0 flex-col gap-4">
      <SecondaryPanel noun="Bucket" plural="Buckets" current={bucket}>
        <BucketPanel project={project} />
      </SecondaryPanel>
      {children}
      <PaletteNewBucket project={project} />
    </div>
  );
}

/**
 * The command palette's New bucket (spec 0088): its own copy of the dialog, since the panel's is not mounted while its
 * sheet is closed below 1024px. Focus goes back to the panel's New bucket button when it is on screen.
 */
function PaletteNewBucket({ project }: { project: string }) {
  const canChange = hasRole(useRole(), "developer");
  const dialog = usePaletteDialog("storage.new_bucket", canChange);
  return canChange ? (
    <NewBucketDialog
      project={project}
      open={dialog.open}
      onOpenChange={dialog.setOpen}
      opener={dialog.opener}
    />
  ) : null;
}
