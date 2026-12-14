import type { ReactNode } from "react";

import { cn } from "@/lib/utils";

/** An empty section inside a card (spec 0074, AC-27): one muted line, no heading and no picture. */
export function EmptyLine({
  children,
  className,
}: {
  children: ReactNode;
  className?: string;
}) {
  return (
    <p className={cn("text-body text-ink-muted", className)}>{children}</p>
  );
}
