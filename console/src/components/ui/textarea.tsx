import * as React from "react";
import { cn } from "@/lib/utils";

/** A multi line text field, styled like `Input`: radius-md, the 2px brand focus ring with offset. */
function Textarea({ className, ...props }: React.ComponentProps<"textarea">) {
  return (
    <textarea
      data-slot="textarea"
      className={cn(
        "flex min-h-24 w-full min-w-0 rounded-md border border-input bg-surface px-3 py-2 text-sm transition-colors outline-none placeholder:text-ink-subtle focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2 focus-visible:ring-offset-background disabled:cursor-not-allowed disabled:bg-surface-subtle disabled:opacity-50 read-only:bg-surface-subtle aria-invalid:border-destructive",
        className,
      )}
      {...props}
    />
  );
}

export { Textarea };
