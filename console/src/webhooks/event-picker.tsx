import type { WebhookEventType } from "@orvano/management";
import type { UseQueryResult } from "@tanstack/react-query";

import { LoadError } from "@/components/states/load-error";
import { Loading } from "@/components/states/loading";
import { Checkbox } from "@/components/ui/checkbox";
import { Label } from "@/components/ui/label";

/** What the event picker needs of the event types read. */
export type EventTypesQuery = Pick<
  UseQueryResult<{ data: readonly WebhookEventType[] }>,
  "data" | "error" | "isError" | "refetch"
>;

/**
 * The event picker once its types are read; until then the read's own state (spec 0098, AC-10), while the rest of the
 * dialog, with its free patterns, works.
 */
export function EventTypesField({
  query,
  ...picker
}: Omit<Parameters<typeof EventPicker>[0], "types"> & {
  query: EventTypesQuery;
}) {
  if (query.data) {
    return <EventPicker types={query.data.data} {...picker} />;
  }
  return query.isError ? (
    <LoadError compact error={query.error} retry={() => void query.refetch()} />
  ) : (
    <Loading thing="the event types" />
  );
}

/**
 * The event picker (spec 0057, AC-23): one checkbox per deliverable type from `webhook_event_type.list`, in the
 * server's order, each with its summary. A type picked here matches every table or bucket; the free pattern field
 * beside it narrows to one, such as `db.default.posts.*`.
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
