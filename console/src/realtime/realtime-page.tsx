"use client";

import { PageHeader } from "@/components/page-header";
import { serviceNav } from "@/shell/nav";
import { useGuardedProjectId } from "@/shell/project-guard";

import { RoomRulesSection } from "./room-rules-section";

const item = serviceNav.realtime;

/** `/console/project/realtime/` (spec 0044): the Room rules section until the live inspector of feature 53. */
export function RealtimePage() {
  const project = useGuardedProjectId();
  return (
    <div className="mx-auto flex w-full max-w-7xl flex-col gap-6">
      <PageHeader title={item.title} description={item.description} />
      <RoomRulesSection project={project} />
    </div>
  );
}
