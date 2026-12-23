import { LoadError } from "@/components/states/load-error";
import { useQuery } from "@tanstack/react-query";
import { ChevronsUpDown } from "lucide-react";
import { useEffect, useState } from "react";

import type { ProjectId } from "@orvano/management";

import { shortId } from "@/audit-log/audit-events";
import { Button } from "@/components/ui/button";
import {
  Command,
  CommandGroup,
  CommandInput,
  CommandItem,
  CommandList,
  CommandLoading,
} from "@/components/ui/command";
import {
  Popover,
  PopoverContent,
  PopoverTrigger,
} from "@/components/ui/popover";
import { management } from "@/lib/api/transport";
import { cn } from "@/lib/utils";

import { quote } from "./filter";
import { useDatabaseName } from "../database-name";

import { rowsKey, uuidPattern } from "./rows";

/** A chosen related row: its ID and the display value shown for it. */
export type Picked = { id: string; label: string };

/** The search filter for typed text (AC-14): `id.eq` for a UUID, else `<display>.contains`, none when empty. */
export function pickerFilter(display: string, typed: string): string | null {
  const text = typed.trim();
  if (text === "") {
    return "";
  }
  if (uuidPattern.test(text)) {
    return `id.eq.${quote(text)}`;
  }
  return display === "id" ? null : `${display}.contains.${quote(text)}`;
}

function useDebounced(value: string, ms: number): string {
  const [debounced, setDebounced] = useState(value);
  useEffect(() => {
    const timer = setTimeout(() => setDebounced(value), ms);
    return () => clearTimeout(timer);
  }, [value, ms]);
  return debounced;
}

/**
 * The relation picker (AC-14): a combobox showing the chosen row's display value or "None", whose search asks the
 * target table for 10 rows, debounced by 250 ms. "None" comes first for an optional column.
 */
export function RelationPicker({
  id,
  project,
  target,
  display,
  value,
  optional,
  invalid,
  describedBy,
  disabled,
  onChange,
}: {
  id: string;
  project: string;
  target: string;
  display: string;
  value: Picked | null;
  optional: boolean;
  invalid?: boolean;
  describedBy?: string;
  disabled?: boolean;
  onChange: (next: Picked | null) => void;
}) {
  // A relation's target is a table of the same database (spec 0094, AC-26).
  const database = useDatabaseName();
  const [open, setOpen] = useState(false);
  const [typed, setTyped] = useState("");
  const search = useDebounced(typed, 250);
  const filter = pickerFilter(display, search);
  const fields = display === "id" ? "id" : `id,${display}`;

  const results = useQuery({
    queryKey: [...rowsKey(project, database, target), "picker", fields, filter],
    queryFn: ({ signal }) =>
      management.tableRow.list(
        database,
        target,
        {
          filter: filter || undefined,
          select: fields,
          sort: display,
          limit: 10,
        },
        { project: project as ProjectId, signal },
      ),
    enabled: open && filter !== null,
    retry: false,
  });
  const searching = typed !== search || results.isFetching;
  const rows = filter === null ? [] : (results.data?.data ?? []);
  const labelOf = (row: Record<string, unknown>) => {
    const shown = row[display];
    return shown === null || shown === undefined
      ? String(row.id)
      : String(shown);
  };

  return (
    <Popover
      open={open}
      onOpenChange={(next) => {
        setOpen(next);
        if (!next) {
          setTyped("");
        }
      }}
    >
      <PopoverTrigger asChild>
        <Button
          id={id}
          type="button"
          variant="secondary"
          role="combobox"
          aria-expanded={open}
          aria-invalid={invalid ? true : undefined}
          aria-describedby={describedBy}
          disabled={disabled}
          className="w-full justify-between font-normal"
        >
          <span className={cn("truncate", !value && "text-ink-muted")}>
            {value ? value.label : "None"}
          </span>
          <ChevronsUpDown aria-hidden="true" className="text-ink-muted" />
        </Button>
      </PopoverTrigger>
      <PopoverContent align="start" className="w-80 p-0">
        <Command shouldFilter={false} label={`Search ${target}`}>
          <CommandInput
            value={typed}
            onValueChange={setTyped}
            placeholder={
              display === "id"
                ? "Paste an ID"
                : `Search ${display} or paste an ID`
            }
          />
          <CommandList>
            {optional && (
              <CommandGroup>
                <CommandItem
                  value="__none__"
                  onSelect={() => {
                    onChange(null);
                    setOpen(false);
                  }}
                >
                  None
                </CommandItem>
              </CommandGroup>
            )}
            {searching && rows.length === 0 ? (
              <CommandLoading>Searching…</CommandLoading>
            ) : results.isError ? (
              // Enter here is the button's: the list around it would choose its first item.
              <div
                className="p-2"
                onKeyDown={(event) => event.stopPropagation()}
              >
                <LoadError
                  compact
                  error={results.error}
                  retry={() => void results.refetch()}
                />
              </div>
            ) : rows.length === 0 ? (
              // Not CommandEmpty: "None" is an item, so cmdk would never show it.
              <p className="py-4 text-center text-small text-ink-muted">
                No rows match
              </p>
            ) : (
              <CommandGroup>
                {rows.map((row) => {
                  const rowId = String(row.id);
                  const label = labelOf(row);
                  return (
                    <CommandItem
                      key={rowId}
                      value={rowId}
                      onSelect={() => {
                        onChange({ id: rowId, label });
                        setOpen(false);
                      }}
                    >
                      <span className="min-w-0 flex-1 truncate">{label}</span>
                      <span className="shrink-0 font-mono text-mono-small text-ink-muted">
                        {shortId(rowId)}
                      </span>
                    </CommandItem>
                  );
                })}
              </CommandGroup>
            )}
          </CommandList>
        </Command>
      </PopoverContent>
    </Popover>
  );
}
