import { useContext } from "react";

import { InTableContext } from "@/components/ui/table";
import { cn } from "@/lib/utils";
import {
  Tooltip,
  TooltipContent,
  TooltipTrigger,
} from "@/components/ui/tooltip";
import {
  formatExact,
  formatWhen,
  toDate,
  useNow,
  type TimeValue,
} from "@/lib/time";

/**
 * A time as the console shows it (spec 0074, AC-26): a `<time dateTime>` with relative text under 24 hours, otherwise a
 * short date and 24 hour time, `tabular-nums`, and the exact ISO time in a tooltip.
 */
export function When({
  value,
  fallback = null,
  className,
}: {
  /** The time; `null` (no time yet) shows `fallback`, such as "Never". */
  value: TimeValue | null;
  fallback?: string | null;
  className?: string;
}) {
  const now = useNow();
  const inTable = useContext(InTableContext);
  const exact = value === null ? "" : formatExact(value);
  if (value === null || exact === "") {
    return fallback;
  }
  const text = formatWhen(value, now);
  return (
    <Tooltip>
      <TooltipTrigger asChild>
        <time
          dateTime={toDate(value).toISOString()}
          tabIndex={inTable ? 0 : undefined}
          className={cn(
            "tabular-nums",
            inTable &&
              "rounded-sm outline-none focus-visible:ring-2 focus-visible:ring-ring",
            className,
          )}
        >
          {text}
        </time>
      </TooltipTrigger>
      <TooltipContent>{exact}</TooltipContent>
    </Tooltip>
  );
}
