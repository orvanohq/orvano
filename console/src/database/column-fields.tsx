import { LoadError } from "@/components/states/load-error";
import { X } from "lucide-react";
import { useState } from "react";

import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import {
  Field,
  FieldDescription,
  FieldError,
  FieldLabel,
} from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import { Textarea } from "@/components/ui/textarea";

import {
  columnTypeLabels,
  enumValuePattern,
  enumValueRule,
  maxEnumValues,
  type ColumnFormValues,
  type DatetimeMode,
} from "./column-shape";
import {
  columnTypes,
  onDeleteLabels,
  onDeleteValues,
  onRowDeleteLabels,
  onRowDeleteValues,
  type ColumnTypeName,
  type OnDeleteValue,
  type OnRowDeleteValue,
} from "./operations";

/** The keys of one column's fields, which errors and focus use. */
export type ColumnField = keyof ColumnFormValues;
export type ColumnErrors = Partial<Record<ColumnField, string>>;

/** The id of one column field, so a dialog can focus the first one with an error. */
export function columnFieldId(prefix: string, field: ColumnField) {
  return `${prefix}-${field}`;
}

/**
 * The fields of one column (spec 0034, AC-4 and AC-5): name, type, required, unique, enum values, relation target and
 * on delete, a file column's bucket and row delete action (spec 0051), and a default input that fits the type. In
 * `edit` mode the type is fixed and unique is left to the Indexes tab (`alter_column` has no `unique`).
 */
export function ColumnFields({
  idPrefix,
  value,
  onChange,
  errors,
  targets,
  buckets,
  bucketsFailed,
  mode,
  disabled,
}: {
  idPrefix: string;
  value: ColumnFormValues;
  onChange: (next: ColumnFormValues) => void;
  errors: ColumnErrors;
  targets: readonly string[];
  /** The project's bucket names, `undefined` while they load. */
  buckets?: readonly string[];
  /** The bucket names did not load: why, and how to read them again (spec 0098, AC-10). */
  bucketsFailed?: { error: unknown; retry: () => void };
  mode: "add" | "edit";
  disabled?: boolean;
}) {
  const id = (field: ColumnField) => columnFieldId(idPrefix, field);
  const set = (changes: Partial<ColumnFormValues>) =>
    onChange({ ...value, ...changes });
  const described = (field: ColumnField, help?: boolean) =>
    [help ? `${id(field)}-help` : null, `${id(field)}-error`]
      .filter(Boolean)
      .join(" ");

  return (
    <div className="grid gap-4 sm:grid-cols-2">
      <Field data-invalid={errors.name ? true : undefined}>
        <FieldLabel htmlFor={id("name")}>Name</FieldLabel>
        <Input
          id={id("name")}
          value={value.name}
          disabled={disabled}
          autoComplete="off"
          spellCheck={false}
          className="font-mono"
          aria-required="true"
          aria-invalid={errors.name ? true : undefined}
          aria-describedby={described("name")}
          onChange={(event) => set({ name: event.target.value })}
        />
        <FieldError id={`${id("name")}-error`}>{errors.name}</FieldError>
      </Field>

      <Field data-invalid={errors.type ? true : undefined}>
        <FieldLabel htmlFor={id("type")}>Type</FieldLabel>
        {mode === "edit" ? (
          <Input
            id={id("type")}
            value={columnTypeLabels[value.type]}
            readOnly
            disabled
            aria-describedby={`${id("type")}-help`}
          />
        ) : (
          <Select
            value={value.type}
            disabled={disabled}
            onValueChange={(next) =>
              set({
                type: next as ColumnTypeName,
                defaultText: "",
                datetimeMode: "none",
                unique: next === "json" ? false : value.unique,
              })
            }
          >
            <SelectTrigger
              id={id("type")}
              className="w-full"
              aria-invalid={errors.type ? true : undefined}
              aria-describedby={described("type")}
            >
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              {columnTypes.map((type) => (
                <SelectItem key={type} value={type}>
                  {columnTypeLabels[type]}
                </SelectItem>
              ))}
            </SelectContent>
          </Select>
        )}
        {mode === "edit" && (
          <FieldDescription id={`${id("type")}-help`}>
            A type can&apos;t change. Drop the column and add a new one instead.
          </FieldDescription>
        )}
        <FieldError id={`${id("type")}-error`}>{errors.type}</FieldError>
      </Field>

      <div className="flex flex-col gap-3 sm:col-span-2">
        <CheckField
          id={id("required")}
          label="Required"
          help="Every row must have a value."
          checked={value.required}
          disabled={disabled}
          error={errors.required}
          onChange={(required) => set({ required })}
        />
        {mode === "add" && value.type !== "json" && (
          <CheckField
            id={id("unique")}
            label="Unique"
            help="No two rows may hold the same value. Adds a unique index."
            checked={value.unique}
            disabled={disabled}
            error={errors.unique}
            onChange={(unique) => set({ unique })}
          />
        )}
        {mode === "edit" && (
          <p className="text-small text-ink-muted">
            To make values unique, or stop them being unique, change the
            column&apos;s index on the Indexes tab.
          </p>
        )}
      </div>

      {value.type === "enum" && (
        <div className="sm:col-span-2">
          <EnumValues
            id={id("values")}
            values={value.values}
            disabled={disabled}
            error={errors.values}
            onChange={(values) =>
              set({
                values,
                defaultText: values.includes(value.defaultText)
                  ? value.defaultText
                  : mode === "add"
                    ? ""
                    : value.defaultText,
              })
            }
          />
        </div>
      )}

      {value.type === "relation" && (
        <>
          <Field data-invalid={errors.references ? true : undefined}>
            <FieldLabel htmlFor={id("references")}>Points at table</FieldLabel>
            {mode === "edit" ? (
              <Input
                id={id("references")}
                value={value.references}
                readOnly
                disabled
                className="font-mono"
              />
            ) : (
              <Select
                value={value.references || undefined}
                disabled={disabled}
                onValueChange={(references) => set({ references })}
              >
                <SelectTrigger
                  id={id("references")}
                  className="w-full font-mono"
                  aria-invalid={errors.references ? true : undefined}
                  aria-describedby={described("references")}
                >
                  <SelectValue placeholder="Choose a table" />
                </SelectTrigger>
                <SelectContent>
                  {targets.map((table) => (
                    <SelectItem key={table} value={table} className="font-mono">
                      {table}
                    </SelectItem>
                  ))}
                </SelectContent>
              </Select>
            )}
            <FieldError id={`${id("references")}-error`}>
              {errors.references}
            </FieldError>
          </Field>
          <Field data-invalid={errors.onDelete ? true : undefined}>
            <FieldLabel htmlFor={id("onDelete")}>
              When the row it points at is deleted
            </FieldLabel>
            <Select
              value={value.onDelete}
              disabled={disabled}
              onValueChange={(next) => set({ onDelete: next as OnDeleteValue })}
            >
              <SelectTrigger
                id={id("onDelete")}
                className="w-full"
                aria-invalid={errors.onDelete ? true : undefined}
                aria-describedby={described("onDelete")}
              >
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                {onDeleteValues.map((v) => (
                  <SelectItem key={v} value={v}>
                    {onDeleteLabels[v]}
                  </SelectItem>
                ))}
              </SelectContent>
            </Select>
            <FieldError id={`${id("onDelete")}-error`}>
              {errors.onDelete}
            </FieldError>
          </Field>
        </>
      )}

      {value.type === "file" && (
        <>
          <Field data-invalid={errors.bucket ? true : undefined}>
            <FieldLabel htmlFor={id("bucket")}>Bucket</FieldLabel>
            <Select
              value={value.bucket || undefined}
              disabled={disabled || buckets === undefined}
              onValueChange={(bucket) => set({ bucket })}
            >
              <SelectTrigger
                id={id("bucket")}
                className="w-full font-mono"
                aria-invalid={errors.bucket ? true : undefined}
                aria-describedby={described("bucket", true)}
              >
                <SelectValue
                  placeholder={
                    buckets !== undefined
                      ? "Choose a bucket"
                      : bucketsFailed
                        ? "The buckets did not load"
                        : "Loading buckets…"
                  }
                />
              </SelectTrigger>
              <SelectContent>
                {bucketChoices(buckets, value.bucket).map((bucket) => (
                  <SelectItem key={bucket} value={bucket} className="font-mono">
                    {bucket}
                  </SelectItem>
                ))}
              </SelectContent>
            </Select>
            {buckets === undefined && bucketsFailed && (
              <LoadError compact {...bucketsFailed} />
            )}
            <FieldDescription id={`${id("bucket")}-help`}>
              {buckets !== undefined && buckets.length === 0
                ? "This project has no buckets yet. Create one in Storage first."
                : "The column holds IDs of files in this bucket. A row answers a link only when the reader may read the file."}
            </FieldDescription>
            <FieldError id={`${id("bucket")}-error`}>
              {errors.bucket}
            </FieldError>
          </Field>
          <Field data-invalid={errors.onRowDelete ? true : undefined}>
            <FieldLabel htmlFor={id("onRowDelete")}>
              When a row is deleted
            </FieldLabel>
            <Select
              value={value.onRowDelete}
              disabled={disabled}
              onValueChange={(next) =>
                set({ onRowDelete: next as OnRowDeleteValue })
              }
            >
              <SelectTrigger
                id={id("onRowDelete")}
                className="w-full"
                aria-invalid={errors.onRowDelete ? true : undefined}
                aria-describedby={described("onRowDelete", true)}
              >
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                {onRowDeleteValues.map((v) => (
                  <SelectItem key={v} value={v}>
                    {onRowDeleteLabels[v]}
                  </SelectItem>
                ))}
              </SelectContent>
            </Select>
            <FieldDescription id={`${id("onRowDelete")}-help`}>
              Deleting the file runs under the bucket&apos;s rules for the
              caller who deleted the row.
            </FieldDescription>
            <FieldError id={`${id("onRowDelete")}-error`}>
              {errors.onRowDelete}
            </FieldError>
          </Field>
        </>
      )}

      {value.type !== "file" && value.type !== "relation" && (
        <div className="sm:col-span-2">
          <DefaultField
            id={id("defaultText")}
            value={value}
            disabled={disabled}
            error={errors.defaultText}
            onChange={set}
          />
        </div>
      )}
    </div>
  );
}

/** The bucket select's choices: every bucket, plus the column's own when it is gone, so the field still shows it. */
function bucketChoices(
  buckets: readonly string[] | undefined,
  current: string,
): string[] {
  const names = [...(buckets ?? [])];
  if (current !== "" && !names.includes(current)) {
    names.unshift(current);
  }
  return names;
}

function CheckField({
  id,
  label,
  help,
  checked,
  disabled,
  error,
  onChange,
}: {
  id: string;
  label: string;
  help: string;
  checked: boolean;
  disabled?: boolean;
  error?: string;
  onChange: (checked: boolean) => void;
}) {
  return (
    <div className="flex items-start gap-3">
      <Checkbox
        id={id}
        checked={checked}
        disabled={disabled}
        className="mt-0.5"
        aria-describedby={`${id}-help ${id}-error`}
        aria-invalid={error ? true : undefined}
        onCheckedChange={(next) => onChange(next === true)}
      />
      <div className="flex flex-col gap-0.5">
        <label htmlFor={id} className="text-body font-medium text-ink">
          {label}
        </label>
        <p id={`${id}-help`} className="text-small text-ink-muted">
          {help}
        </p>
        <FieldError id={`${id}-error`}>{error}</FieldError>
      </div>
    </div>
  );
}

/** The enum's values: type one and add it, remove any; checked against spec 0028's pattern and repeats. */
function EnumValues({
  id,
  values,
  disabled,
  error,
  onChange,
}: {
  id: string;
  values: string[];
  disabled?: boolean;
  error?: string;
  onChange: (values: string[]) => void;
}) {
  const [draft, setDraft] = useState("");
  const [problem, setProblem] = useState<string | null>(null);

  const add = () => {
    const next = draft.trim();
    if (next === "") {
      return;
    }
    if (!enumValuePattern.test(next)) {
      setProblem(enumValueRule);
      return;
    }
    if (values.includes(next)) {
      setProblem(`${next} is already a value.`);
      return;
    }
    if (values.length >= maxEnumValues) {
      setProblem(`Use at most ${maxEnumValues} values.`);
      return;
    }
    setProblem(null);
    setDraft("");
    onChange([...values, next]);
  };

  const shown = problem ?? error;
  return (
    <fieldset className="flex flex-col gap-2">
      <legend className="mb-1 text-body font-medium text-ink">Values</legend>
      {values.length > 0 ? (
        <ul aria-label="Enum values" className="flex flex-wrap gap-1.5">
          {values.map((v) => (
            <li
              key={v}
              className="inline-flex h-7 items-center gap-1 rounded-sm bg-surface-subtle pr-0.5 pl-2 font-mono text-mono-small text-ink"
            >
              {v}
              <Button
                type="button"
                variant="ghost"
                size="icon-sm"
                className="size-6"
                disabled={disabled}
                aria-label={`Remove value ${v}`}
                onClick={() => onChange(values.filter((x) => x !== v))}
              >
                <X aria-hidden="true" />
              </Button>
            </li>
          ))}
        </ul>
      ) : (
        <p className="text-small text-ink-muted">No values yet.</p>
      )}
      <div className="flex gap-2">
        <label htmlFor={id} className="sr-only">
          New value
        </label>
        <Input
          id={id}
          value={draft}
          disabled={disabled}
          autoComplete="off"
          spellCheck={false}
          placeholder="A value, like draft"
          className="font-mono"
          aria-invalid={shown ? true : undefined}
          aria-describedby={`${id}-error`}
          onChange={(event) => {
            setDraft(event.target.value);
            setProblem(null);
          }}
          onKeyDown={(event) => {
            if (event.key === "Enter") {
              event.preventDefault();
              add();
            }
          }}
        />
        <Button
          type="button"
          variant="secondary"
          disabled={disabled}
          onClick={add}
        >
          Add value
        </Button>
      </div>
      <FieldError id={`${id}-error`}>{shown}</FieldError>
    </fieldset>
  );
}

/** The default, as an input that fits the column's type (spec 0034, *Defaults*). */
function DefaultField({
  id,
  value,
  disabled,
  error,
  onChange,
}: {
  id: string;
  value: ColumnFormValues;
  disabled?: boolean;
  error?: string;
  onChange: (changes: Partial<ColumnFormValues>) => void;
}) {
  const invalid = error ? true : undefined;
  const describedBy = `${id}-help ${id}-error`;
  const help: Record<string, string> = {
    text: "Leave it empty for no default.",
    integer: "A whole number. Leave it empty for no default.",
    decimal: "A number like 12.50. Leave it empty for no default.",
    json: "Any JSON value but null. Leave it empty for no default.",
    boolean: "Used when a row is created without a value.",
    enum: "One of the values, used when a row is created without one.",
    datetime: "Now uses the time each row is created.",
  };

  let control;
  switch (value.type) {
    case "boolean":
    case "enum": {
      const options =
        value.type === "boolean"
          ? [
              { value: "true", label: "Yes" },
              { value: "false", label: "No" },
            ]
          : value.values.map((v) => ({ value: v, label: v }));
      control = (
        <Select
          value={value.defaultText === "" ? "__none" : value.defaultText}
          disabled={disabled}
          onValueChange={(next) =>
            onChange({ defaultText: next === "__none" ? "" : next })
          }
        >
          <SelectTrigger
            id={id}
            className="w-full"
            aria-invalid={invalid}
            aria-describedby={describedBy}
          >
            <SelectValue />
          </SelectTrigger>
          <SelectContent>
            <SelectItem value="__none">No default</SelectItem>
            {options.map((o) => (
              <SelectItem key={o.value} value={o.value}>
                {o.label}
              </SelectItem>
            ))}
          </SelectContent>
        </Select>
      );
      break;
    }
    case "datetime":
      control = (
        <div className="flex flex-col gap-2 sm:flex-row">
          <Select
            value={value.datetimeMode}
            disabled={disabled}
            onValueChange={(next) =>
              onChange({ datetimeMode: next as DatetimeMode })
            }
          >
            <SelectTrigger
              id={id}
              className="w-full sm:w-48"
              aria-invalid={invalid}
              aria-describedby={describedBy}
            >
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              <SelectItem value="none">No default</SelectItem>
              <SelectItem value="now">Now</SelectItem>
              <SelectItem value="fixed">A fixed time</SelectItem>
            </SelectContent>
          </Select>
          {value.datetimeMode === "fixed" && (
            <>
              <label htmlFor={`${id}-time`} className="sr-only">
                Default time
              </label>
              <Input
                id={`${id}-time`}
                value={value.defaultText}
                disabled={disabled}
                placeholder="2026-12-08T09:30:00Z"
                className="font-mono"
                autoComplete="off"
                spellCheck={false}
                aria-invalid={invalid}
                aria-describedby={describedBy}
                onChange={(event) =>
                  onChange({ defaultText: event.target.value })
                }
              />
            </>
          )}
        </div>
      );
      break;
    case "json":
      control = (
        <Textarea
          id={id}
          value={value.defaultText}
          disabled={disabled}
          rows={4}
          spellCheck={false}
          className="font-mono"
          aria-invalid={invalid}
          aria-describedby={describedBy}
          onChange={(event) => onChange({ defaultText: event.target.value })}
        />
      );
      break;
    default:
      control = (
        <Input
          id={id}
          value={value.defaultText}
          disabled={disabled}
          inputMode={
            value.type === "integer"
              ? "numeric"
              : value.type === "decimal"
                ? "decimal"
                : undefined
          }
          autoComplete="off"
          spellCheck={false}
          className={value.type === "text" ? undefined : "font-mono"}
          aria-invalid={invalid}
          aria-describedby={describedBy}
          onChange={(event) => onChange({ defaultText: event.target.value })}
        />
      );
  }

  return (
    <Field data-invalid={invalid}>
      <FieldLabel htmlFor={id}>Default</FieldLabel>
      {control}
      <FieldDescription id={`${id}-help`}>
        {value.type === "datetime" && value.datetimeMode === "fixed"
          ? "An ISO 8601 time with its offset, like 2026-12-08T09:30:00Z."
          : help[value.type]}
      </FieldDescription>
      <FieldError id={`${id}-error`}>{error}</FieldError>
    </Field>
  );
}
