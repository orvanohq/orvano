"use client";

import type { ReactNode } from "react";

import { useGuardedProjectId } from "@/shell/project-guard";

import { BucketPanel } from "./bucket-panel";

/** The Storage area's frame (spec 0052, AC-7): the Buckets panel flush with the rail, then the page. */
export function StorageFrame({ children }: { children: ReactNode }) {
  const project = useGuardedProjectId();
  return (
    <div className="-m-6 flex min-h-[calc(100svh-3rem)] flex-col lg:flex-row">
      <BucketPanel project={project} />
      <div className="flex min-w-0 flex-1 flex-col gap-4 p-6">{children}</div>
    </div>
  );
}
