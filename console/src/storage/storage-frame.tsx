import type { ReactNode } from "react";

import { useSearchParams } from "@/router/navigation";
import { useGuardedProjectId } from "@/shell/project-guard";
import { SecondaryPanel } from "@/shell/secondary-panel";

import { BucketPanel } from "./bucket-panel";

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
    </div>
  );
}
