import type { ReactNode } from "react";

import { useSearchParams } from "@/router/navigation";
import { useGuardedProjectId } from "@/shell/project-guard";
import { SecondaryPanel } from "@/shell/secondary-panel";

import { FunctionPanel } from "./function-panel";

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
    </div>
  );
}
