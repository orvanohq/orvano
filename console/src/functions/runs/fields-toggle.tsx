"use client";

import { ChevronRight } from "lucide-react";
import { useId, useState } from "react";

import { Button } from "@/components/ui/button";
import { cn } from "@/lib/utils";

import { SafeText } from "../text";

/** A log entry's structured fields behind a **Fields** toggle, as formatted JSON escaped like every log text (AC-9). */
export function FieldsToggle({ fields }: { fields: Record<string, unknown> }) {
  const [open, setOpen] = useState(false);
  const id = useId();
  return (
    <div className="flex flex-col gap-1">
      <Button
        type="button"
        variant="ghost"
        size="sm"
        className="self-start"
        aria-expanded={open}
        aria-controls={id}
        onClick={() => setOpen((v) => !v)}
      >
        <ChevronRight
          aria-hidden="true"
          data-icon="inline-start"
          className={cn("transition-transform", open && "rotate-90")}
        />
        Fields
      </Button>
      <pre
        id={id}
        hidden={!open}
        className="overflow-auto rounded-md bg-surface-subtle p-2 font-mono text-mono-small whitespace-pre-wrap break-all text-ink"
      >
        {open && <SafeText text={JSON.stringify(fields, null, 2)} />}
      </pre>
    </div>
  );
}
