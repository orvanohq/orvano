"use client";

import type { WebhookEventType } from "@orvano/management";

import { Checkbox } from "@/components/ui/checkbox";
import { Label } from "@/components/ui/label";

/**
 * The event picker (spec 0057, AC-23): one checkbox per deliverable type from `webhook_event_type.list`, in the
 * server's order, each with its summary. A type picked here matches every table or bucket; the free pattern field
 * beside it narrows to one, such as `db.posts.*`.
 */
export function EventPicker({
  id,
  types,
  value,
  onChange,
  describedBy,
  invalid,
}: {
  id: string;
  types: readonly WebhookEventType[];
  value: readonly string[];
  onChange: (next: string[]) => void;
  describedBy: string;
  invalid: boolean;
}) {
  const chosen = new Set(value);
  const toggle = (type: string, on: boolean) => {
    const next = new Set(chosen);
    if (on) {
      next.add(type);
    } else {
      next.delete(type);
    }
    onChange(types.map((t) => t.type).filter((t) => next.has(t)));
  };

  return (
    <fieldset
      className="flex flex-col gap-2"
      aria-describedby={describedBy}
      aria-invalid={invalid ? true : undefined}
    >
      <legend className="mb-1 text-small font-medium text-ink">Events</legend>
      <div className="flex max-h-56 flex-col gap-2 overflow-y-auto rounded-md border border-border p-3">
        {types.map((type) => {
          const box = `${id}-${type.type.replaceAll(".", "-")}`;
          return (
            <div key={type.type} className="flex items-start gap-2">
              <Checkbox
                id={box}
                checked={chosen.has(type.type)}
                onCheckedChange={(on) => toggle(type.type, on === true)}
                aria-describedby={`${box}-summary`}
                className="mt-0.5"
              />
              <div className="flex flex-col">
                <Label
                  htmlFor={box}
                  className="font-mono text-mono-small font-normal"
                >
                  {type.type}
                </Label>
                <span
                  id={`${box}-summary`}
                  className="text-small text-ink-muted"
                >
                  {type.summary}
                </span>
              </div>
            </div>
          );
        })}
      </div>
    </fieldset>
  );
}
