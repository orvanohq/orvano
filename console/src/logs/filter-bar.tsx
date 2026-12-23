import { Search, X } from "lucide-react";
import { useId, useRef, useState, type ReactNode } from "react";

import type { FunctionId, RequestId } from "@orvano/management";

import { Button } from "@/components/ui/button";
import { Field, FieldLabel } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";

import {
  browserZone,
  fromLocalInput,
  hasFilters,
  logServices,
  maxSearch,
  orderLabels,
  rangeLabels,
  rangeValues,
  requestIdPattern,
  serviceLabels,
  toLocalInput,
  type LogFilters,
  type Order,
  type Range,
} from "./filters";
import { levelLabels, logLevels } from "./follow";
import type { ProblemField } from "./problems";

const all = "all";

/** A function the Function filter offers. */
export type FunctionChoice = { id: string; name: string };

/** A labelled select of the bar, with an optional message or note under it, tied by `aria-describedby`. */
function BarSelect({
  label,
  value,
  choices,
  disabled,
  note,
  error,
  errorId,
  onRetry,
  onChange,
}: {
  label: string;
  value: string;
  choices: readonly { value: string; label: string }[];
  disabled?: boolean;
  note?: string;
  error?: string;
  /** The ID of a hint elsewhere on the page that also describes this filter. */
  errorId?: string;
  /** The choices did not load: shows Try again under the note, which is then an alert. */
  onRetry?: () => void;
  onChange: (value: string) => void;
}) {
  const id = useId();
  const noteId = `${id}-note`;
  const describedBy =
    [note || error ? noteId : null, errorId ?? null]
      .filter(Boolean)
      .join(" ") || undefined;
  return (
    <Field className="w-52">
      <FieldLabel htmlFor={id}>{label}</FieldLabel>
      <Select value={value} disabled={disabled} onValueChange={onChange}>
        <SelectTrigger
          id={id}
          className="w-full"
          aria-describedby={describedBy}
          aria-invalid={error ? true : undefined}
        >
          <SelectValue />
        </SelectTrigger>
        <SelectContent>
          {choices.map((choice) => (
            <SelectItem key={choice.value} value={choice.value}>
              {choice.label}
            </SelectItem>
          ))}
        </SelectContent>
      </Select>
      {(error || note) && (
        <p
          id={noteId}
          role={onRetry ? "alert" : undefined}
          className={
            error ? "text-small text-danger-ink" : "text-small text-ink-muted"
          }
        >
          {error ?? note}
        </p>
      )}
      {onRetry && (
        <Button
          type="button"
          variant="secondary"
          size="sm"
          className="self-start"
          onClick={onRetry}
        >
          Try again
        </Button>
      )}
    </Field>
  );
}

/** A text filter applied with a button (AC-2): it never starts a search per keystroke. */
function TextFilter({
  label,
  formLabel,
  value,
  maxLength,
  apply,
  icon,
  clearLabel,
  check,
  error,
  onApply,
}: {
  label: string;
  /** The search landmark's own name, apart from the field's label. */
  formLabel: string;
  value: string;
  maxLength?: number;
  apply: string;
  icon?: ReactNode;
  clearLabel: string;
  /** The message for a typed value the API would refuse, or null. */
  check?: (text: string) => string | null;
  error?: string;
  onApply: (text: string | null) => void;
}) {
  const id = useId();
  const input = useRef<HTMLInputElement | null>(null);
  const [text, setText] = useState(value);
  const [message, setMessage] = useState<string | null>(null);
  // A new value from the address (a link, Show this request, Clear filters) replaces the draft. The form is never
  // remounted for it, so focus stays on the field or button that applied it (WCAG 2.4.3).
  const [applied, setApplied] = useState(value);
  if (applied !== value) {
    setApplied(value);
    setText(value);
    setMessage(null);
  }
  const shown = message ?? error ?? null;
  return (
    <form
      role="search"
      aria-label={formLabel}
      className="flex flex-wrap items-start gap-2"
      onSubmit={(event) => {
        event.preventDefault();
        const trimmed = text.trim();
        const problem = trimmed && check ? check(trimmed) : null;
        setMessage(problem);
        if (!problem) {
          onApply(trimmed || null);
        }
      }}
    >
      <Field className="w-64">
        <FieldLabel htmlFor={id}>{label}</FieldLabel>
        <Input
          ref={input}
          id={id}
          type="search"
          value={text}
          maxLength={maxLength}
          autoComplete="off"
          spellCheck={false}
          aria-invalid={shown ? true : undefined}
          aria-describedby={shown ? `${id}-error` : undefined}
          onChange={(event) => setText(event.target.value)}
        />
        {shown && (
          <p id={`${id}-error`} className="text-small text-danger-ink">
            {shown}
          </p>
        )}
      </Field>
      <Button type="submit" variant="secondary" className="mt-6">
        {icon}
        {apply}
      </Button>
      {value && (
        <Button
          type="button"
          variant="ghost"
          className="mt-6"
          onClick={() => {
            setText("");
            setMessage(null);
            // This button leaves with the value, so focus goes back to the field.
            input.current?.focus();
            onApply(null);
          }}
        >
          <X aria-hidden="true" data-icon="inline-start" />
          {clearLabel}
        </Button>
      )}
    </form>
  );
}

/** The From and To fields of a custom range, applied with **Apply range** (AC-2, AC-3). */
function CustomRange({
  filters,
  error,
  errorId,
  onApply,
}: {
  filters: LogFilters;
  error?: string;
  errorId?: string;
  onApply: (since: string, until: string) => void;
}) {
  const id = useId();
  const [from, setFrom] = useState(
    filters.since ? toLocalInput(filters.since) : "",
  );
  const [to, setTo] = useState(
    filters.until ? toLocalInput(filters.until) : "",
  );
  const [message, setMessage] = useState<string | null>(null);
  // Applied times come back through the address; they replace the fields without a remount, so focus stays.
  const range = `${filters.since ?? ""}|${filters.until ?? ""}`;
  const [applied, setApplied] = useState(range);
  if (applied !== range) {
    setApplied(range);
    setFrom(filters.since ? toLocalInput(filters.since) : "");
    setTo(filters.until ? toLocalInput(filters.until) : "");
    setMessage(null);
  }
  const shown = message ?? error ?? null;
  const zoneId = `${id}-zone`;
  const describedBy = [zoneId, shown ? `${id}-error` : null, errorId ?? null]
    .filter(Boolean)
    .join(" ");
  return (
    <form
      aria-label="Custom range"
      className="flex flex-wrap items-start gap-2"
      onSubmit={(event) => {
        event.preventDefault();
        const since = fromLocalInput(from);
        const until = fromLocalInput(to);
        if (!since || !until) {
          setMessage("Enter a start and an end.");
          return;
        }
        if (Date.parse(since) > Date.parse(until)) {
          setMessage("The start must be before the end.");
          return;
        }
        setMessage(null);
        onApply(since, until);
      }}
    >
      <Field className="w-56">
        <FieldLabel htmlFor={`${id}-from`}>From</FieldLabel>
        <Input
          id={`${id}-from`}
          type="datetime-local"
          value={from}
          aria-invalid={shown ? true : undefined}
          aria-describedby={describedBy}
          onChange={(event) => setFrom(event.target.value)}
        />
      </Field>
      <Field className="w-56">
        <FieldLabel htmlFor={`${id}-to`}>To</FieldLabel>
        <Input
          id={`${id}-to`}
          type="datetime-local"
          value={to}
          aria-invalid={shown ? true : undefined}
          aria-describedby={describedBy}
          onChange={(event) => setTo(event.target.value)}
        />
      </Field>
      <Button type="submit" variant="secondary" className="mt-6">
        Apply range
      </Button>
      <div className="flex basis-full flex-col gap-1">
        <p id={zoneId} className="text-small text-ink-muted">
          Times are in {browserZone()}.
        </p>
        {shown && (
          <p id={`${id}-error`} className="text-small text-danger-ink">
            {shown}
          </p>
        )}
      </div>
    </form>
  );
}

/**
 * The filter bar (spec 0071, AC-2): Time, Service, Level, Function and Order apply at once; Request ID, the search and
 * a custom range apply with their buttons. **Clear filters** keeps the mode.
 */
export function FilterBar({
  filters,
  errors,
  rangeErrorId,
  functions,
  functionsFailed,
  onRetryFunctions,
  onChange,
}: {
  filters: LogFilters;
  /** Messages for filters a refused read named (AC-8). */
  errors: Partial<Record<ProblemField, string>>;
  /** The ID of the `logs.range_too_wide` hint, which also describes the Time filter. */
  rangeErrorId?: string;
  functions: readonly FunctionChoice[] | undefined;
  /** A page of the functions did not load, so the Function filter's list is not whole (spec 0098, AC-10). */
  functionsFailed: boolean;
  onRetryFunctions: () => void;
  /** Applies `changes` on top of the current filters, or resets every filter but the mode when it is `null`. */
  onChange: (changes: Partial<LogFilters> | null) => void;
}) {
  const live = filters.live;
  const byRequest = filters.request_id !== null;
  // Custom shows its fields once chosen, before any range is applied.
  const [customChosen, setCustomChosen] = useState(false);
  const bar = useRef<HTMLDivElement | null>(null);
  const range: Range = customChosen ? "custom" : filters.range;

  const functionChoices = [
    { value: all, label: "All" },
    ...(functions ?? []).map((fn) => ({ value: fn.id, label: fn.name })),
  ];
  if (
    filters.function &&
    !functionChoices.some((choice) => choice.value === filters.function)
  ) {
    functionChoices.push({ value: filters.function, label: filters.function });
  }

  return (
    <div ref={bar} className="flex flex-col gap-4">
      <div className="flex flex-wrap items-start gap-4">
        {!live && (
          <BarSelect
            label="Time"
            value={range}
            disabled={byRequest}
            note={
              byRequest ? "A request ID searches every kept day." : undefined
            }
            error={range === "custom" && !byRequest ? undefined : errors.time}
            errorId={rangeErrorId}
            choices={rangeValues.map((value) => ({
              value,
              label: rangeLabels[value],
            }))}
            onChange={(value) => {
              const next = value as Range;
              if (next === "custom") {
                setCustomChosen(true);
                return;
              }
              setCustomChosen(false);
              onChange({ range: next, since: null, until: null });
            }}
          />
        )}
        <BarSelect
          label="Service"
          value={filters.service ?? all}
          error={errors.service}
          choices={[
            { value: all, label: "All" },
            ...logServices.map((value) => ({
              value,
              label: serviceLabels[value] ?? value,
            })),
          ]}
          onChange={(value) =>
            onChange({
              service:
                value === all
                  ? null
                  : (logServices.find((s) => s === value) ?? null),
            })
          }
        />
        <BarSelect
          label="Level"
          value={filters.level ?? all}
          error={errors.level}
          choices={[
            { value: all, label: "All" },
            ...logLevels.map((value) => ({
              value,
              label: levelLabels[value] ?? value,
            })),
          ]}
          onChange={(value) =>
            onChange({
              level:
                value === all
                  ? null
                  : (logLevels.find((l) => l === value) ?? null),
            })
          }
        />
        <BarSelect
          label="Function"
          value={filters.function ?? all}
          error={errors.function}
          note={
            functionsFailed
              ? functions === undefined
                ? "The functions did not load."
                : "Some functions did not load."
              : functions === undefined && filters.function === null
                ? "Loading the functions…"
                : undefined
          }
          onRetry={functionsFailed ? onRetryFunctions : undefined}
          choices={functionChoices}
          onChange={(value) =>
            onChange({
              function: value === all ? null : (value as FunctionId),
            })
          }
        />
        {!live && (
          <BarSelect
            label="Order"
            value={filters.order}
            error={errors.order}
            choices={(["desc", "asc"] as const).map((value) => ({
              value,
              label: orderLabels[value],
            }))}
            onChange={(value) =>
              onChange({ order: value === "asc" ? "asc" : ("desc" as Order) })
            }
          />
        )}
      </div>
      {!live && range === "custom" && !byRequest && (
        <CustomRange
          filters={filters}
          error={errors.time}
          errorId={rangeErrorId}
          // customChosen stays set: the address catches up a render later, and the form must not unmount meanwhile
          // (focus would fall to the page body). A preset or Clear filters resets it.
          onApply={(since, until) => {
            onChange({ range: "custom", since, until });
          }}
        />
      )}
      <div className="flex flex-wrap items-start gap-4">
        {!live && (
          <TextFilter
            label="Request ID"
            formLabel="Find a request"
            value={filters.request_id ?? ""}
            apply="Show request"
            clearLabel="Clear request"
            error={errors.request_id}
            check={(text) =>
              requestIdPattern.test(text)
                ? null
                : "Use a request ID (req_ and 26 letters and digits)."
            }
            onApply={(text) =>
              onChange({ request_id: (text as RequestId | null) ?? null })
            }
          />
        )}
        <TextFilter
          label="Search messages"
          formLabel="Message search"
          value={filters.q ?? ""}
          maxLength={maxSearch}
          apply="Search"
          icon={<Search aria-hidden="true" data-icon="inline-start" />}
          clearLabel="Clear search"
          error={errors.q}
          onApply={(text) => onChange({ q: text })}
        />
        {hasFilters(filters) && (
          <Button
            type="button"
            variant="ghost"
            className="mt-6"
            onClick={() => {
              // This button leaves with the filters: focus moves to the first filter that stays enabled.
              bar.current
                ?.querySelector<HTMLElement>(
                  '[role="combobox"]:not([disabled])',
                )
                ?.focus();
              setCustomChosen(false);
              onChange(null);
            }}
          >
            Clear filters
          </Button>
        )}
      </div>
    </div>
  );
}
