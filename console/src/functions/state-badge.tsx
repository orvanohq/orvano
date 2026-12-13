import { CircleCheck, CircleDashed, CircleX, Loader2 } from "lucide-react";

import type { FunctionInfo } from "@orvano/management";

import { functionState, stateText } from "./functions";

/** A function's state as an icon and words (spec 0068, AC-1), never colour alone. */
export function FunctionStateBadge({ fn }: { fn: FunctionInfo }) {
  const state = functionState(fn);
  const Icon =
    state === "live"
      ? CircleCheck
      : state === "building"
        ? Loader2
        : state === "failed"
          ? CircleX
          : CircleDashed;
  return (
    <span className="inline-flex items-center gap-1.5 text-body text-ink">
      <Icon
        aria-hidden="true"
        className={
          state === "live"
            ? "size-4 text-success"
            : state === "failed"
              ? "size-4 text-danger"
              : state === "building"
                ? "size-4 animate-spin text-ink-muted"
                : "size-4 text-ink-muted"
        }
      />
      {stateText[state]}
    </span>
  );
}
