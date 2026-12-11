"use client";

import { PageHeader } from "@/components/page-header";
import { serviceNav } from "@/shell/nav";
import { useGuardedProjectId } from "@/shell/project-guard";

import { ConnectionsSection } from "./connections-section";
import { InspectorSection } from "./inspector-section";
import { RoomRulesSection } from "./room-rules-section";

const item = serviceNav.realtime;

/** `/console/project/realtime/`: Connections and Live events (spec 0050), then Room rules (spec 0044). */
export function RealtimePage() {
  const project = useGuardedProjectId();
  return (
    <div className="mx-auto flex w-full max-w-7xl flex-col gap-6">
      <PageHeader title={item.title} description={item.description} />
      <ConnectionsSection project={project} />
      <InspectorSection project={project} />
      <RoomRulesSection project={project} />
    </div>
  );
}
