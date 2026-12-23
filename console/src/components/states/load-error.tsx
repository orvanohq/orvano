import { OrvanoApiError, OrvanoNetworkError } from "orvano";

import { Button } from "@/components/ui/button";
import { cn } from "@/lib/utils";

/**
 * Every load failure (spec 0074, AC-27): the problem's own words and its `hint`, with Try again, which refetches.
 * `compact` fits a narrow column (the Tables, Buckets and Functions panels).
 */
export function LoadError({
  error,
  retry,
  compact = false,
}: {
  error: unknown;
  retry: () => void;
  compact?: boolean;
}) {
  const [title, body] =
    error instanceof OrvanoApiError
      ? [error.detail, error.hint]
      : error instanceof OrvanoNetworkError
        ? [
            "Could not reach Orvano",
            "Check that the server is running and your connection works.",
          ]
        : ["Something went wrong", "Try again."];
  return (
    <div
      role="alert"
      className={cn(
        "flex flex-col items-start rounded-md border border-danger bg-danger-subtle text-ink",
        compact ? "gap-2 p-3 text-small" : "gap-3 p-4 text-body",
      )}
    >
      <div className="flex flex-col gap-1">
        <p className="font-semibold">{title}</p>
        {body && <p>{body}</p>}
      </div>
      <Button
        type="button"
        variant="secondary"
        size={compact ? "sm" : "default"}
        onClick={retry}
      >
        Try again
      </Button>
    </div>
  );
}
