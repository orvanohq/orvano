import type { ReactNode } from "react";

import { cn } from "@/lib/utils";

/**
 * A page's container (spec 0074, AC-28). `full` takes the whole width, for tables, logs, streams and editors (Logs,
 * Users, Audit log, Webhooks, Approvals, and the Rows, SQL console, Files and Runs tabs inside their areas). `form`,
 * for settings and forms, stops at 1280px and keeps a single field at most 640px wide.
 */
export function Page({
  width,
  className,
  children,
}: {
  width: "full" | "form";
  className?: string;
  children: ReactNode;
}) {
  return (
    <div
      data-width={width}
      className={cn(
        "mx-auto flex w-full min-w-0 flex-col gap-6",
        width === "form" && "max-w-7xl **:data-[slot=field]:max-w-160",
        className,
      )}
    >
      {children}
    </div>
  );
}
