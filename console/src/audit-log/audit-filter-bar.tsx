"use client";

import { SlidersHorizontal, X } from "lucide-react";
import { useId, useState, type KeyboardEvent, type ReactNode } from "react";

import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import {
  Popover,
  PopoverContent,
  PopoverDescription,
  PopoverHeader,
  PopoverTitle,
  PopoverTrigger,
} from "@/components/ui/popover";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import type { ProjectBody } from "@/lib/api/types";

import { actorTypeLabels } from "./actor-label";
import { shortId } from "./audit-events";
import {
  actorTypes,
  fromLocalInput,
  hasFilters,
  moreFields,
  toLocalInput,
  type AuditFilters,
  type FilterField,
} from "./filters";

const all = "all";
const custom = "custom";

const timeOptions = [
  { value: all, label: "All time" },
  { value: "24h", label: "Last 24 hours" },
  { value: "7d", label: "Last 7 days" },
  { value: "30d", label: "Last 30 days" },
  { value: custom, label: "Custom" },
] as const;

/**
 * The filter bar (spec 0014, AC-17): Project, Actor type, Action and Time, then "More filters" (Actor ID, Target type,
 * Target ID, Request ID) with a count of the ones set, and "Clear filters" while any is set. A select applies at once;
 * a text field on Enter or when it loses focus. A bad value shows its message beside the field.
 */
export function AuditFilterBar({
  filters,
  errors,
  projects,
  onChange,
}: {
  filters: AuditFilters;
  errors: Partial<Record<FilterField, string>>;
  projects: ProjectBody[] | undefined;
  /** Applies `changes` on top of the latest filters, or clears every filter when it is `null`. */
  onChange: (changes: Partial<AuditFilters> | null) => void;
}) {
  const set = (changes: Partial<AuditFilters>) => onChange(changes);

  const customTime =
    filters.occurred_from !== undefined || filters.occurred_until !== undefined;
  // Custom shows its two fields while times are set, or once chosen and before any time is typed.
  const [customChosen, setShowCustom] = useState(false);
  const time = filters.range ?? (customTime || customChosen ? custom : all);

  const projectKnown =
    !filters.project_id ||
    projects?.some((project) => project.id === filters.project_id) === true;
  const moreSet = moreFields.filter((field) => filters[field] !== undefined);
  const moreHasError = moreFields.some((field) => errors[field]);

  return (
    <section
      aria-label="Filters"
      className="flex flex-col gap-3 rounded-lg border border-border bg-surface p-4"
    >
      <div className="flex flex-wrap items-start gap-3">
        <SelectFilter
          label="Project"
          value={filters.project_id ?? all}
          error={errors.project_id}
          onValueChange={(value) =>
            set({ project_id: value === all ? undefined : value })
          }
          className="w-52"
        >
          <SelectItem value={all}>All projects</SelectItem>
          {projects?.map((project) => (
            <SelectItem key={project.id} value={project.id}>
              {project.name}
            </SelectItem>
          ))}
          {!projectKnown && filters.project_id && (
            <SelectItem value={filters.project_id}>
              {shortId(filters.project_id)}
              {projects ? " (deleted)" : ""}
            </SelectItem>
          )}
        </SelectFilter>

        <SelectFilter
          label="Actor type"
          value={
            actorTypes.includes(filters.actor_type as never)
              ? (filters.actor_type as string)
              : filters.actor_type
                ? "bad"
                : all
          }
          error={errors.actor_type}
          onValueChange={(value) =>
            set({ actor_type: value === all ? undefined : value })
          }
          className="w-44"
        >
          <SelectItem value={all}>Anyone</SelectItem>
          {actorTypes.map((type) => (
            <SelectItem key={type} value={type}>
              {actorTypeLabels[type].label}
            </SelectItem>
          ))}
          {filters.actor_type &&
            !actorTypes.includes(filters.actor_type as never) && (
              <SelectItem value="bad">{filters.actor_type}</SelectItem>
            )}
        </SelectFilter>

        <TextFilter
          label="Action"
          value={filters.action}
          error={errors.action}
          placeholder="api_key.created or api_key.*"
          mono
          onApply={(action) => set({ action })}
          className="w-64"
        />

        <SelectFilter
          label="Time"
          value={time}
          error={errors.range}
          onValueChange={(value) => {
            if (value === custom) {
              setShowCustom(true);
              set({ range: undefined });
              return;
            }
            setShowCustom(false);
            set({
              range: value === all ? undefined : value,
              occurred_from: undefined,
              occurred_until: undefined,
            });
          }}
          className="w-44"
        >
          {timeOptions.map((option) => (
            <SelectItem key={option.value} value={option.value}>
              {option.label}
            </SelectItem>
          ))}
        </SelectFilter>

        {time === custom && (
          <>
            <TimeFilter
              label="From"
              value={filters.occurred_from}
              error={errors.occurred_from}
              onApply={(occurred_from) => set({ occurred_from })}
            />
            <TimeFilter
              label="To"
              value={filters.occurred_until}
              error={errors.occurred_until}
              onApply={(occurred_until) => set({ occurred_until })}
            />
          </>
        )}

        <div className="flex items-end gap-2 self-stretch pt-6">
          <Popover>
            <PopoverTrigger asChild>
              <Button
                variant="secondary"
                aria-invalid={moreHasError || undefined}
              >
                <SlidersHorizontal aria-hidden="true" />
                More filters
                {moreSet.length > 0 && (
                  <span className="rounded-sm bg-brand-subtle px-1.5 text-caption text-brand-ink">
                    {moreSet.length}
                    <span className="sr-only"> set</span>
                  </span>
                )}
              </Button>
            </PopoverTrigger>
            <PopoverContent align="start" className="w-80">
              <PopoverHeader>
                <PopoverTitle>More filters</PopoverTitle>
                <PopoverDescription className="text-caption text-ink-muted">
                  Exact matches. Press Enter or leave a field to apply it.
                </PopoverDescription>
              </PopoverHeader>
              <TextFilter
                label="Actor ID"
                value={filters.actor_id}
                error={errors.actor_id}
                placeholder="acc_…, key_…, agt_… or usr_…"
                mono
                onApply={(actor_id) => set({ actor_id })}
              />
              <TextFilter
                label="Target type"
                value={filters.target_type}
                error={errors.target_type}
                placeholder="api_key"
                mono
                onApply={(target_type) => set({ target_type })}
              />
              <TextFilter
                label="Target ID"
                value={filters.target_id}
                error={errors.target_id}
                placeholder="An ID or a name"
                mono
                onApply={(target_id) => set({ target_id })}
              />
              <TextFilter
                label="Request ID"
                value={filters.request_id}
                error={errors.request_id}
                placeholder="req_…"
                mono
                onApply={(request_id) => set({ request_id })}
              />
            </PopoverContent>
          </Popover>
          {hasFilters(filters) && (
            <Button
              variant="ghost"
              onClick={() => {
                setShowCustom(false);
                onChange(null);
              }}
            >
              <X aria-hidden="true" />
              Clear filters
            </Button>
          )}
        </div>
      </div>
      {moreHasError && (
        <p className="text-caption text-danger">
          A value under More filters needs fixing before the list loads.
        </p>
      )}
    </section>
  );
}

function FieldMessage({ id, error }: { id: string; error?: string }) {
  return error ? (
    <p id={id} className="max-w-64 text-caption text-danger">
      {error}
    </p>
  ) : null;
}

function SelectFilter({
  label,
  value,
  error,
  onValueChange,
  className,
  children,
}: {
  label: string;
  value: string;
  error?: string;
  onValueChange: (value: string) => void;
  className?: string;
  children: ReactNode;
}) {
  const id = useId();
  return (
    <div className="flex flex-col gap-1.5">
      <Label htmlFor={id} className="text-ink">
        {label}
      </Label>
      <SelectFilterTrigger
        id={id}
        value={value}
        error={error}
        onValueChange={onValueChange}
        className={className}
      >
        {children}
      </SelectFilterTrigger>
      <FieldMessage id={`${id}-error`} error={error} />
    </div>
  );
}

function SelectFilterTrigger({
  id,
  value,
  error,
  onValueChange,
  className,
  children,
}: {
  id: string;
  value: string;
  error?: string;
  onValueChange: (value: string) => void;
  className?: string;
  children: ReactNode;
}) {
  return (
    <Select value={value} onValueChange={onValueChange}>
      <SelectTrigger
        id={id}
        className={className}
        aria-invalid={error ? true : undefined}
        aria-describedby={error ? `${id}-error` : undefined}
      >
        <SelectValue />
      </SelectTrigger>
      <SelectContent>{children}</SelectContent>
    </Select>
  );
}

/** A text filter: typed freely, applied on Enter or when it loses focus. */
function TextFilter({
  label,
  value,
  error,
  placeholder,
  mono,
  onApply,
  className,
}: {
  label: string;
  value: string | undefined;
  error?: string;
  placeholder?: string;
  mono?: boolean;
  onApply: (value: string | undefined) => void;
  className?: string;
}) {
  const id = useId();
  const [draft, setDraft] = useState(value ?? "");
  // The address changed (Clear filters, back, a "Filter by" action): the field follows it.
  const [shown, setShown] = useState(value);
  if (shown !== value) {
    setShown(value);
    setDraft(value ?? "");
  }

  const apply = () => {
    const next = draft.trim();
    if (next !== (value ?? "")) {
      onApply(next === "" ? undefined : next);
    }
  };

  return (
    <div className={`flex flex-col gap-1.5 ${className ?? ""}`}>
      <Label htmlFor={id} className="text-ink">
        {label}
      </Label>
      <Input
        id={id}
        value={draft}
        placeholder={placeholder}
        spellCheck={false}
        autoComplete="off"
        className={mono ? "font-mono text-mono-small" : undefined}
        aria-invalid={error ? true : undefined}
        aria-describedby={error ? `${id}-error` : undefined}
        onChange={(event) => setDraft(event.target.value)}
        onBlur={apply}
        onKeyDown={(event: KeyboardEvent<HTMLInputElement>) => {
          if (event.key === "Enter") {
            event.preventDefault();
            apply();
          }
        }}
      />
      <FieldMessage id={`${id}-error`} error={error} />
    </div>
  );
}

/** A Custom time field: typed in local time, stored and sent as UTC with `Z`. */
function TimeFilter({
  label,
  value,
  error,
  onApply,
}: {
  label: string;
  value: string | undefined;
  error?: string;
  onApply: (value: string | undefined) => void;
}) {
  const id = useId();
  const [draft, setDraft] = useState(toLocalInput(value));
  const [shown, setShown] = useState(value);
  if (shown !== value) {
    setShown(value);
    setDraft(toLocalInput(value));
  }

  const apply = () => {
    const next = fromLocalInput(draft);
    if (next !== value) {
      onApply(next);
    }
  };

  return (
    <div className="flex flex-col gap-1.5">
      <Label htmlFor={id} className="text-ink">
        {label}
      </Label>
      <Input
        id={id}
        type="datetime-local"
        step={1}
        value={draft}
        className="w-56"
        aria-invalid={error ? true : undefined}
        aria-describedby={error ? `${id}-error` : `${id}-zone`}
        onChange={(event) => setDraft(event.target.value)}
        onBlur={apply}
        onKeyDown={(event: KeyboardEvent<HTMLInputElement>) => {
          if (event.key === "Enter") {
            event.preventDefault();
            apply();
          }
        }}
      />
      {error ? (
        <FieldMessage id={`${id}-error`} error={error} />
      ) : (
        <p id={`${id}-zone`} className="text-caption text-ink-muted">
          Your local time
        </p>
      )}
    </div>
  );
}
