import { useEffect, useState } from "react";

import { cn } from "@/lib/utils";

/**
 * A part that is loading but is not a table or list (spec 0074, AC-27): one polite `role="status"` line, `Loading
 * {thing}…`. Give the thing in words ("the preview", "your role").
 */
export function Loading({
  thing,
  className,
}: {
  thing: string;
  className?: string;
}) {
  return (
    <p role="status" className={cn("text-small text-ink-muted", className)}>
      Loading {thing}…
    </p>
  );
}

/**
 * A table or list that is loading (spec 0074, AC-27): `rows` skeleton rows 36px high with `columns` cells, shown only
 * after 300ms so a fast answer never flashes, with no shimmer under reduced motion. Screen readers hear `label` at
 * once.
 */
export function TableSkeleton({
  label,
  columns = 3,
  rows = 3,
}: {
  label: string;
  columns?: number;
  rows?: number;
}) {
  const [shown, setShown] = useState(false);
  useEffect(() => {
    const timer = setTimeout(() => setShown(true), 300);
    return () => clearTimeout(timer);
  }, []);
  return (
    <div
      role="status"
      aria-busy="true"
      className="flex flex-col rounded-lg border border-border bg-surface"
    >
      <span className="sr-only">{label}</span>
      {shown &&
        Array.from({ length: rows }, (_, row) => (
          <div
            key={row}
            aria-hidden="true"
            className="flex h-9 items-center gap-4 border-b border-border px-4 last:border-b-0"
          >
            {Array.from({ length: columns }, (_, column) => (
              <div
                key={column}
                className="h-3 flex-1 rounded-sm bg-surface-subtle motion-safe:animate-pulse"
              />
            ))}
          </div>
        ))}
      {!shown && <div aria-hidden="true" style={{ height: rows * 36 }} />}
    </div>
  );
}
