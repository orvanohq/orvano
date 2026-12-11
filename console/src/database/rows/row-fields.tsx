"use client";

import type { ColumnModel, Schema } from "@orvano/management";

import { Button } from "@/components/ui/button";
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

import { defaultWords } from "../operations";
import { findTable } from "../schema";

import { RelationPicker } from "./relation-picker";
import { displayColumn, kindOf } from "./rows";
import { nowText } from "./values";

/** The id of a column's input, for labels, errors and the first field's focus. */
export function fieldId(prefix: string, column: string) {
  return `${prefix}-${column}`;
}

/** The select item that stands for "no value" (Radix refuses an empty item value). */
const noneItem = "__none__";

/**
 * One labelled input per column (AC-13): the column name in mono, "Required" for a required column with no default,
 * "Default: …" on insert, and the field's error below it. `texts` holds each field's text and `labels` the display
 * value of each picked relation.
 */
export function RowFields({
  idPrefix,
  project,
  schema,
  columns,
  mode,
  texts,
  labels,
  errors,
  disabled,
  onText,
  onLabel,
}: {
  idPrefix: string;
  project: string;
  schema: Schema;
  columns: ColumnModel[];
  mode: "insert" | "edit";
  texts: Record<string, string>;
  labels: Record<string, string>;
  errors: Record<string, string>;
  disabled?: boolean;
  onText: (column: string, text: string) => void;
  onLabel: (column: string, label: string) => void;
}) {
  return (
    <div className="flex flex-col gap-4">
      {columns.map((column) => {
        const id = fieldId(idPrefix, column.name);
        const error = errors[column.name];
        const hasDefault =
          column.default !== null && column.default !== undefined;
        const help =
          mode === "insert" && hasDefault
            ? `Default: ${defaultWords(column.default, column.type)}`
            : null;
        const describedBy = [help ? `${id}-help` : null, `${id}-error`]
          .filter(Boolean)
          .join(" ");
        const required = column.required && !hasDefault;
        return (
          <Field key={column.name} data-invalid={error ? true : undefined}>
            <FieldLabel htmlFor={id} className="flex items-baseline gap-2">
              <span className="font-mono text-mono">{column.name}</span>
              {required && (
                <span className="text-caption font-normal text-ink-muted">
                  Required
                </span>
              )}
            </FieldLabel>
            <FieldInput
              id={id}
              project={project}
              schema={schema}
              column={column}
              text={texts[column.name] ?? ""}
              label={labels[column.name]}
              optional={!column.required}
              invalid={Boolean(error)}
              describedBy={describedBy}
              disabled={disabled}
              onText={(text) => onText(column.name, text)}
              onLabel={(label) => onLabel(column.name, label)}
            />
            {help && (
              <FieldDescription id={`${id}-help`}>{help}</FieldDescription>
            )}
            <FieldError id={`${id}-error`}>{error}</FieldError>
          </Field>
        );
      })}
    </div>
  );
}

function FieldInput({
  id,
  project,
  schema,
  column,
  text,
  label,
  optional,
  invalid,
  describedBy,
  disabled,
  onText,
  onLabel,
}: {
  id: string;
  project: string;
  schema: Schema;
  column: ColumnModel;
  text: string;
  label: string | undefined;
  optional: boolean;
  invalid: boolean;
  describedBy: string;
  disabled?: boolean;
  onText: (text: string) => void;
  onLabel: (label: string) => void;
}) {
  const common = {
    id,
    disabled,
    "aria-invalid": invalid ? true : undefined,
    "aria-describedby": describedBy,
  } as const;
  const kind = kindOf(column);

  switch (kind) {
    case "text":
      return (
        <Textarea
          {...common}
          value={text}
          rows={1}
          className="max-h-36 min-h-9 field-sizing-content"
          onChange={(e) => onText(e.target.value)}
        />
      );
    case "json":
      return (
        <Textarea
          {...common}
          value={text}
          rows={3}
          spellCheck={false}
          className="max-h-72 min-h-20 font-mono text-mono-small field-sizing-content"
          onChange={(e) => onText(e.target.value)}
        />
      );
    case "boolean":
    case "enum": {
      const options =
        kind === "boolean" ? ["true", "false"] : (column.values ?? []);
      const words = (v: string) =>
        kind === "boolean" ? (v === "true" ? "True" : "False") : v;
      return (
        <Select
          value={text === "" ? (optional ? noneItem : "") : text}
          disabled={disabled}
          onValueChange={(next) => onText(next === noneItem ? "" : next)}
        >
          <SelectTrigger
            id={id}
            className="w-full"
            aria-invalid={invalid ? true : undefined}
            aria-describedby={describedBy}
          >
            <SelectValue placeholder="Choose a value" />
          </SelectTrigger>
          <SelectContent>
            {optional && <SelectItem value={noneItem}>None</SelectItem>}
            {options.map((v) => (
              <SelectItem key={v} value={v}>
                {words(v)}
              </SelectItem>
            ))}
          </SelectContent>
        </Select>
      );
    }
    case "datetime":
      return (
        <div className="flex gap-2">
          <Input
            {...common}
            value={text}
            autoComplete="off"
            spellCheck={false}
            placeholder="2026-12-08T09:30:00Z"
            className="font-mono"
            onChange={(e) => onText(e.target.value)}
          />
          <Button
            type="button"
            variant="secondary"
            disabled={disabled}
            aria-label={`Now, for ${column.name}`}
            onClick={() => onText(nowText())}
          >
            Now
          </Button>
        </div>
      );
    case "relation": {
      const target = column.references ?? "";
      return (
        <RelationPicker
          id={id}
          project={project}
          target={target}
          display={displayColumn(findTable(schema, target))}
          value={text === "" ? null : { id: text, label: label ?? text }}
          optional={optional}
          invalid={invalid}
          describedBy={describedBy}
          disabled={disabled}
          onChange={(picked) => {
            onText(picked?.id ?? "");
            onLabel(picked?.label ?? "");
          }}
        />
      );
    }
    default:
      return (
        <Input
          {...common}
          value={text}
          autoComplete="off"
          spellCheck={false}
          inputMode={
            kind === "integer"
              ? "numeric"
              : kind === "decimal"
                ? "decimal"
                : undefined
          }
          className={
            kind === "integer" || kind === "decimal" ? undefined : "font-mono"
          }
          placeholder={
            kind === "owner_id"
              ? "usr_…"
              : kind === "file"
                ? "fil_…"
                : undefined
          }
          onChange={(e) => onText(e.target.value)}
        />
      );
  }
}
