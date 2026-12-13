"use client";

import { useId } from "react";

import { Field, FieldLabel } from "@/components/ui/field";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";

const all = "all";

/** A labelled filter select whose first choice means no filter (the Runs outcome and the Logs level, spec 0068). */
export function SelectFilter({
  label,
  value,
  options,
  labels,
  allLabel,
  onChange,
}: {
  label: string;
  value: string | null;
  options: readonly string[];
  labels: Record<string, string>;
  allLabel: string;
  onChange: (value: string | null) => void;
}) {
  const id = useId();
  return (
    <Field className="w-56">
      <FieldLabel htmlFor={id}>{label}</FieldLabel>
      <Select
        value={value ?? all}
        onValueChange={(next) => onChange(next === all ? null : next)}
      >
        <SelectTrigger id={id} className="w-full">
          <SelectValue />
        </SelectTrigger>
        <SelectContent>
          <SelectItem value={all}>{allLabel}</SelectItem>
          {options.map((option) => (
            <SelectItem key={option} value={option}>
              {labels[option] ?? option}
            </SelectItem>
          ))}
        </SelectContent>
      </Select>
    </Field>
  );
}
