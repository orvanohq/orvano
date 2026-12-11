"use client";

import { Controller, type UseFormReturn } from "react-hook-form";
import { z } from "zod";

import type { Bucket } from "@orvano/management";

import { TextField } from "@/auth/text-field";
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

import { bucketNamePattern } from "./buckets";
import { splitBytes, toBytes, units, type SizeUnit } from "./sizes";

/** A MIME type or a `type/*` family, lowercase (spec 0041). */
const mimePattern =
  /^[a-z0-9][a-z0-9!#$&^_.+-]*\/(\*|[a-z0-9][a-z0-9!#$&^_.+-]*)$/;

/** Allowed types typed as a comma separated list; blank parts are dropped, so an empty field allows any type. */
export function typesOf(text: string) {
  return text
    .split(/[,\s]+/)
    .map((part) => part.trim())
    .filter((part) => part.length > 0);
}

export const bucketSchema = z
  .object({
    name: z.string().trim(),
    amount: z.string().trim(),
    unit: z.enum(["KiB", "MiB", "GiB"]),
    types: z.string(),
    public: z.boolean(),
  })
  .superRefine((values, ctx) => {
    if (!bucketNamePattern.test(values.name) || values.name === "buckets") {
      ctx.addIssue({
        code: "custom",
        path: ["name"],
        message:
          "Use 1 to 63 lowercase letters, digits, _ and -, starting with a letter or digit (not buckets).",
      });
    }
    const amount = Number(values.amount);
    if (
      values.amount === "" ||
      !Number.isFinite(amount) ||
      toBytes(amount, values.unit) === null
    ) {
      ctx.addIssue({
        code: "custom",
        path: ["amount"],
        message: "Enter a size of at least 1 byte, as a whole number of bytes.",
      });
    }
    const types = typesOf(values.types);
    const bad = types.find((t) => !mimePattern.test(t));
    if (bad !== undefined) {
      ctx.addIssue({
        code: "custom",
        path: ["types"],
        message: `${bad} is not a type such as image/png or image/*.`,
      });
    } else if (types.length > 100) {
      ctx.addIssue({
        code: "custom",
        path: ["types"],
        message: "List at most 100 types.",
      });
    }
  });

export type BucketValues = z.infer<typeof bucketSchema>;

/** A new bucket's defaults (AC-8): 50 MiB, any type, private. */
export const newBucketValues: BucketValues = {
  name: "",
  amount: "50",
  unit: "MiB",
  types: "",
  public: false,
};

/** A bucket's values for its Settings form (AC-18). */
export function valuesOf(bucket: Bucket): BucketValues {
  const { amount, unit } = splitBytes(bucket.max_file_size);
  return {
    name: bucket.name,
    amount: String(amount),
    unit,
    types: bucket.allowed_mime_types.join(", "),
    public: bucket.public,
  };
}

/** The bytes of a valid form. */
export function bytesOf(values: BucketValues): number {
  return toBytes(Number(values.amount), values.unit as SizeUnit) ?? 0;
}

/** The server's field names on this form; a type's index (`allowed_mime_types[2]`) lands on the list. */
export function bucketField(
  field: string,
): "name" | "amount" | "types" | "public" | undefined {
  const base = field.replace(/(\[\d+\]|\.\d+)+$/, "");
  return base === "name"
    ? "name"
    : base === "max_file_size"
      ? "amount"
      : base === "allowed_mime_types"
        ? "types"
        : base === "public"
          ? "public"
          : undefined;
}

/** The size, types and Public fields both the New bucket dialog and the Settings tab show. */
export function BucketLimitFields({
  id,
  form,
  disabled = false,
}: {
  id: string;
  form: UseFormReturn<BucketValues>;
  disabled?: boolean;
}) {
  const { errors } = form.formState;
  return (
    <>
      <Field data-invalid={errors.amount ? true : undefined}>
        <FieldLabel htmlFor={`${id}-amount`}>Max file size</FieldLabel>
        <div className="flex gap-2">
          <Input
            id={`${id}-amount`}
            inputMode="decimal"
            autoComplete="off"
            className="w-32"
            disabled={disabled}
            aria-invalid={errors.amount ? true : undefined}
            aria-describedby={`${id}-amount-error`}
            {...form.register("amount")}
          />
          <Controller
            control={form.control}
            name="unit"
            render={({ field }) => (
              <Select
                value={field.value}
                onValueChange={field.onChange}
                disabled={disabled}
              >
                <SelectTrigger aria-label="Size unit" className="w-24">
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  {units.map((u) => (
                    <SelectItem key={u.unit} value={u.unit}>
                      {u.unit}
                    </SelectItem>
                  ))}
                </SelectContent>
              </Select>
            )}
          />
        </div>
        <FieldError id={`${id}-amount-error`}>
          {errors.amount?.message}
        </FieldError>
      </Field>
      <TextField
        label="Allowed types"
        error={errors.types}
        errorId={`${id}-types-error`}
        help={{
          id: `${id}-types-help`,
          text: "Separated by commas, such as image/png or image/*. Leave it empty to allow any type.",
        }}
      >
        <Input
          id={`${id}-types`}
          autoComplete="off"
          spellCheck={false}
          className="font-mono"
          disabled={disabled}
          aria-invalid={errors.types ? true : undefined}
          aria-describedby={`${id}-types-help ${id}-types-error`}
          {...form.register("types")}
        />
      </TextField>
      <Controller
        control={form.control}
        name="public"
        render={({ field }) => (
          <Field
            orientation="horizontal"
            data-invalid={errors.public ? true : undefined}
          >
            <Checkbox
              id={`${id}-public`}
              checked={field.value}
              disabled={disabled}
              onCheckedChange={(on) => field.onChange(on === true)}
              aria-describedby={`${id}-public-help ${id}-public-error`}
            />
            <div className="flex flex-col gap-1">
              <FieldLabel htmlFor={`${id}-public`}>Public</FieldLabel>
              <FieldDescription id={`${id}-public-help`}>
                Anyone with a link can download every file.
              </FieldDescription>
              <FieldError id={`${id}-public-error`}>
                {errors.public?.message}
              </FieldError>
            </div>
          </Field>
        )}
      />
    </>
  );
}
