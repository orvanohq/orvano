import { z } from "zod";

import type { FunctionInfo, UpdateFunctionRequest } from "@orvano/management";

/** Spec 0060 AC-1's outer bounds; an operator's lower maximum comes back as the server's `400` on the field. */
export const limitBounds = {
  timeoutSeconds: { min: 1, max: 300 },
  memoryMb: { min: 128, max: 1024 },
  concurrency: { min: 1, max: 10 },
} as const;

const number = (label: string, min: number, max: number) =>
  z
    .string()
    .trim()
    .min(1, `Enter the ${label}.`)
    .refine((v) => Number.isFinite(Number(v)), "Enter a number.")
    .refine(
      (v) => Number(v) >= min && Number(v) <= max,
      `Use ${min.toLocaleString()} to ${max.toLocaleString()}.`,
    );

/** The Limits form (spec 0068, AC-11): timeout in seconds with up to 3 decimals, memory and concurrency whole. */
export const limitsSchema = z.object({
  timeout: number(
    "timeout",
    limitBounds.timeoutSeconds.min,
    limitBounds.timeoutSeconds.max,
  ).refine((v) => /^\d+(\.\d{1,3})?$/.test(v), "Use at most 3 decimals."),
  memory: number(
    "memory",
    limitBounds.memoryMb.min,
    limitBounds.memoryMb.max,
  ).refine((v) => /^\d+$/.test(v), "Use a whole number."),
  concurrency: number(
    "concurrency",
    limitBounds.concurrency.min,
    limitBounds.concurrency.max,
  ).refine((v) => /^\d+$/.test(v), "Use a whole number."),
});

export type LimitValues = z.infer<typeof limitsSchema>;

/** The form's values for a function: `timeout_ms / 1000` (value sourcing). */
export function limitValues(fn: FunctionInfo): LimitValues {
  return {
    timeout: String(fn.timeout_ms / 1_000),
    memory: String(fn.memory_mb),
    concurrency: String(fn.concurrency),
  };
}

/** Only the limits that differ from the function; the timeout is sent as `Math.round(seconds * 1000)`. */
export function limitChanges(
  fn: FunctionInfo,
  values: LimitValues,
): UpdateFunctionRequest {
  const body: UpdateFunctionRequest = {};
  const timeout = Math.round(Number(values.timeout) * 1_000);
  if (timeout !== fn.timeout_ms) {
    body.timeout_ms = timeout;
  }
  if (Number(values.memory) !== fn.memory_mb) {
    body.memory_mb = Number(values.memory);
  }
  if (Number(values.concurrency) !== fn.concurrency) {
    body.concurrency = Number(values.concurrency);
  }
  return body;
}

/** The server's field names for each form field. */
export const limitFields: Record<string, keyof LimitValues> = {
  timeout_ms: "timeout",
  memory_mb: "memory",
  concurrency: "concurrency",
};
