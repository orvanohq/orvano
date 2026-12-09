"use client";

import { ArrowUpDown, Plus } from "lucide-react";
import { useState } from "react";

import type { ColumnModel, Schema } from "@orvano/management";

import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import {
  Field,
  FieldError,
  FieldLabel,
  FieldLegend,
  FieldSet,
} from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import {
  Popover,
  PopoverContent,
  PopoverTrigger,
} from "@/components/ui/popover";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";

import { findTable } from "../schema";

import {
  filterText,
  maxConditions,
  maxFilterLength,
  operatorsFor,
  sortable,
  sortLabel,
  type Condition,
  type SortKey,
} from "./filter";
import { RelationPicker } from "./relation-picker";
import { displayColumn, kindOf } from "./rows";
import { nowText, readField } from "./values";

/**
 * "+ Filter" (AC-8): a column, an operator the column's type allows and a value input that fits the type; "Add filter"
 * checks the value as the sheet does and adds the condition. Disabled at 20 conditions.
 */
export function FilterPopover({
  project,
  schema,
  columns,
  conditions,
  onAdd,
}: {
  project: string;
  schema: Schema;
  columns: ColumnModel[];
  conditions: Condition[];
  onAdd: (condition: Condition, label?: string) => void;
}) {
  const [open, setOpen] = useState(false);
  const [columnName, setColumnName] = useState(columns[0]?.name ?? "");
  const [choiceId, setChoiceId] = useState("");
  const [text, setText] = useState("");
  const [label, setLabel] = useState("");
  const [picked, setPicked] = useState<string[]>([]);
  const [error, setError] = useState<string | null>(null);

  const column = columns.find((c) => c.name === columnName) ?? columns[0];
  const kind = column ? kindOf(column) : "text";
  const choices = operatorsFor(kind);
  const choice = choices.find((c) => c.id === choiceId) ?? choices[0];

  const reset = (name: string) => {
    setColumnName(name);
    setChoiceId("");
    setText("");
    setLabel("");
    setPicked([]);
    setError(null);
  };

  const add = () => {
    if (!column || !choice) {
      return;
    }
    let condition: Condition;
    if (choice.fixed !== undefined) {
      condition = {
        column: column.name,
        op: choice.op,
        values: [choice.fixed],
      };
    } else if (choice.op === "in") {
      if (picked.length === 0) {
        setError("Choose at least one value.");
        return;
      }
      condition = { column: column.name, op: "in", values: picked };
    } else {
      const result = readField(column, text);
      if (result.kind === "error") {
        setError(result.message);
        return;
      }
      if (result.kind === "none") {
        setError("Enter a value.");
        return;
      }
      condition = {
        column: column.name,
        op: choice.op,
        values: [kind === "text" ? text : text.trim()],
      };
    }
    if (filterText([...conditions, condition]).length > maxFilterLength) {
      setError("This filter would pass the limit of 4,096 characters.");
      return;
    }
    onAdd(condition, kind === "relation" && label ? label : undefined);
    setOpen(false);
    reset(column.name);
  };

  const full = conditions.length >= maxConditions;
  const valueId = "filter-value";
  return (
    <Popover open={open} onOpenChange={setOpen}>
      <PopoverTrigger asChild>
        <Button variant="secondary" size="sm" disabled={full}>
          <Plus aria-hidden="true" data-icon="inline-start" />
          Filter
        </Button>
      </PopoverTrigger>
      <PopoverContent align="start" className="w-80">
        <form
          noValidate
          aria-label="Add a filter"
          className="flex flex-col gap-3"
          onSubmit={(event) => {
            event.preventDefault();
            add();
          }}
        >
          <Field>
            <FieldLabel htmlFor="filter-column">Column</FieldLabel>
            <Select value={column?.name} onValueChange={reset}>
              <SelectTrigger id="filter-column" className="w-full font-mono">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                {columns.map((c) => (
                  <SelectItem key={c.name} value={c.name} className="font-mono">
                    {c.name}
                  </SelectItem>
                ))}
              </SelectContent>
            </Select>
          </Field>
          <Field>
            <FieldLabel htmlFor="filter-operator">Operator</FieldLabel>
            <Select
              value={choice?.id}
              onValueChange={(next) => {
                setChoiceId(next);
                setError(null);
              }}
            >
              <SelectTrigger id="filter-operator" className="w-full">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                {choices.map((c) => (
                  <SelectItem key={c.id} value={c.id}>
                    {c.label}
                  </SelectItem>
                ))}
              </SelectContent>
            </Select>
          </Field>
          {column &&
            choice &&
            choice.fixed === undefined &&
            (choice.op === "in" ? (
              <FieldSet data-invalid={error ? true : undefined}>
                <FieldLegend variant="label">Values</FieldLegend>
                <div className="flex max-h-40 flex-col gap-2 overflow-y-auto">
                  {(column.values ?? []).map((v) => (
                    <label
                      key={v}
                      className="flex items-center gap-2 text-body text-ink"
                    >
                      <Checkbox
                        checked={picked.includes(v)}
                        onCheckedChange={(checked) =>
                          setPicked((list) =>
                            checked === true
                              ? [...list, v]
                              : list.filter((x) => x !== v),
                          )
                        }
                      />
                      {v}
                    </label>
                  ))}
                </div>
                <FieldError>{error}</FieldError>
              </FieldSet>
            ) : (
              <Field data-invalid={error ? true : undefined}>
                <FieldLabel htmlFor={valueId}>Value</FieldLabel>
                <ValueInput
                  id={valueId}
                  project={project}
                  schema={schema}
                  column={column}
                  text={text}
                  label={label}
                  invalid={Boolean(error)}
                  onText={(next) => {
                    setText(next);
                    setError(null);
                  }}
                  onLabel={setLabel}
                />
                <FieldError id={`${valueId}-error`}>{error}</FieldError>
              </Field>
            ))}
          <Button type="submit" className="self-end">
            Add filter
          </Button>
        </form>
      </PopoverContent>
    </Popover>
  );
}

/** The value input of a filter: the sheet's input for the type, kept to one line. */
function ValueInput({
  id,
  project,
  schema,
  column,
  text,
  label,
  invalid,
  onText,
  onLabel,
}: {
  id: string;
  project: string;
  schema: Schema;
  column: ColumnModel;
  text: string;
  label: string;
  invalid: boolean;
  onText: (text: string) => void;
  onLabel: (label: string) => void;
}) {
  const kind = kindOf(column);
  const describedBy = `${id}-error`;
  if (kind === "enum") {
    return (
      <Select value={text} onValueChange={onText}>
        <SelectTrigger
          id={id}
          className="w-full"
          aria-invalid={invalid ? true : undefined}
          aria-describedby={describedBy}
        >
          <SelectValue placeholder="Choose a value" />
        </SelectTrigger>
        <SelectContent>
          {(column.values ?? []).map((v) => (
            <SelectItem key={v} value={v}>
              {v}
            </SelectItem>
          ))}
        </SelectContent>
      </Select>
    );
  }
  if (kind === "relation") {
    const target = column.references ?? "";
    return (
      <RelationPicker
        id={id}
        project={project}
        target={target}
        display={displayColumn(findTable(schema, target))}
        value={text === "" ? null : { id: text, label: label || text }}
        optional={false}
        invalid={invalid}
        describedBy={describedBy}
        onChange={(next) => {
          onText(next?.id ?? "");
          onLabel(next?.label ?? "");
        }}
      />
    );
  }
  const input = (
    <Input
      id={id}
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
        kind === "text" || kind === "integer" || kind === "decimal"
          ? undefined
          : "font-mono"
      }
      aria-invalid={invalid ? true : undefined}
      aria-describedby={describedBy}
      onChange={(e) => onText(e.target.value)}
    />
  );
  return kind === "datetime" ? (
    <div className="flex gap-2">
      {input}
      <Button
        type="button"
        variant="secondary"
        onClick={() => onText(nowText())}
      >
        Now
      </Button>
    </div>
  ) : (
    input
  );
}

/**
 * The Sort button (AC-9): it names the current order and opens a column select (no `json` columns), a direction and
 * "Clear sort". A change applies at once; the console sends one key.
 */
export function SortPopover({
  columns,
  keys,
  onSort,
}: {
  columns: ColumnModel[];
  keys: SortKey[];
  onSort: (key: SortKey | null) => void;
}) {
  const first = keys[0];
  return (
    <Popover>
      <PopoverTrigger asChild>
        <Button variant="secondary" size="sm">
          <ArrowUpDown aria-hidden="true" data-icon="inline-start" />
          {sortLabel(keys)}
        </Button>
      </PopoverTrigger>
      <PopoverContent align="start" className="w-72">
        <div
          role="group"
          aria-label="Sort rows"
          className="flex flex-col gap-3"
        >
          <Field>
            <FieldLabel htmlFor="sort-column">Column</FieldLabel>
            <Select
              value={first?.column ?? ""}
              onValueChange={(column) =>
                onSort({ column, descending: first?.descending ?? false })
              }
            >
              <SelectTrigger id="sort-column" className="w-full font-mono">
                <SelectValue placeholder="Choose a column" />
              </SelectTrigger>
              <SelectContent>
                {columns.filter(sortable).map((c) => (
                  <SelectItem key={c.name} value={c.name} className="font-mono">
                    {c.name}
                  </SelectItem>
                ))}
              </SelectContent>
            </Select>
          </Field>
          <Field>
            <FieldLabel htmlFor="sort-direction">Direction</FieldLabel>
            <Select
              value={first?.descending ? "desc" : "asc"}
              disabled={!first}
              onValueChange={(direction) =>
                first &&
                onSort({
                  column: first.column,
                  descending: direction === "desc",
                })
              }
            >
              <SelectTrigger id="sort-direction" className="w-full">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem value="asc">Ascending</SelectItem>
                <SelectItem value="desc">Descending</SelectItem>
              </SelectContent>
            </Select>
          </Field>
          <Button
            variant="secondary"
            size="sm"
            className="self-start"
            disabled={keys.length === 0}
            onClick={() => onSort(null)}
          >
            Clear sort
          </Button>
        </div>
      </PopoverContent>
    </Popover>
  );
}
