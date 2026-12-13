import {
  CircleCheck,
  CircleSlash,
  CircleX,
  Clock,
  Loader2,
} from "lucide-react";

import type { FunctionBuildStatus } from "@orvano/management";

const text: Record<FunctionBuildStatus, string> &
  Record<string, string | undefined> = {
  queued: "Queued",
  building: "Building",
  succeeded: "Succeeded",
  failed: "Failed",
  canceled: "Canceled",
};

/** A build's status as an icon and words (spec 0068, AC-5), never colour alone. */
export function BuildStatus({ status }: { status: string }) {
  const Icon =
    status === "succeeded"
      ? CircleCheck
      : status === "failed"
        ? CircleX
        : status === "canceled"
          ? CircleSlash
          : status === "building"
            ? Loader2
            : Clock;
  return (
    <span className="inline-flex items-center gap-1.5 text-body text-ink">
      <Icon
        aria-hidden="true"
        className={
          status === "succeeded"
            ? "size-4 text-success"
            : status === "failed"
              ? "size-4 text-danger"
              : status === "building"
                ? "size-4 animate-spin text-ink-muted"
                : "size-4 text-ink-muted"
        }
      />
      {text[status] ?? status}
    </span>
  );
}
