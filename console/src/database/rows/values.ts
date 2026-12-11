import type { ColumnModel } from "@orvano/management";

import { userIdPattern } from "@/users/users";

import { fileLinkOf, kindOf, uuidPattern } from "./rows";

/** What a field's text means: no value, a value to send, or why it cannot be sent (AC-13). */
export type FieldResult =
  | { kind: "none" }
  | { kind: "value"; value: unknown }
  | { kind: "error"; message: string };

const decimalPattern = /^-?[0-9]{1,1000}(\.[0-9]{1,1000})?$/;
const integerPattern = /^-?[0-9]+$/;
/** ISO 8601 with a date, a time and an offset (`Z` or `+02:00`), as spec 0034's defaults. */
const datetimePattern =
  /^(\d{4})-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d{1,6})?)?(Z|[+-]\d{2}:\d{2})$/;

/** A file ID as the API writes it (spec 0051, AC-3): `fil_` and 26 Crockford base32 characters. */
export const filePattern = /^fil_[0-7][0-9a-hjkmnp-tv-z]{25}$/;

const none: FieldResult = { kind: "none" };
const value = (v: unknown): FieldResult => ({ kind: "value", value: v });
const error = (message: string): FieldResult => ({ kind: "error", message });

/** Reads a field's text as the column's wire value (AC-13). An empty field is no value. */
export function readField(column: ColumnModel, text: string): FieldResult {
  const kind = kindOf(column);
  if (kind === "text") {
    if (text === "") {
      return none;
    }
    return text.includes("\u0000")
      ? error("Text can't hold the \\u0000 character.")
      : value(text);
  }
  const trimmed = text.trim();
  if (trimmed === "") {
    return none;
  }
  switch (kind) {
    case "integer": {
      if (!integerPattern.test(trimmed) || trimmed.length > 20) {
        return error("Use a whole number, like 42.");
      }
      const big = BigInt(trimmed);
      return big > BigInt(Number.MAX_SAFE_INTEGER) ||
        big < BigInt(Number.MIN_SAFE_INTEGER)
        ? error("Use a number between -9007199254740991 and 9007199254740991.")
        : value(Number(big));
    }
    case "decimal":
      return decimalPattern.test(trimmed)
        ? value(trimmed)
        : error("Use a number like 12.50.");
    case "boolean":
      return trimmed === "true" || trimmed === "false"
        ? value(trimmed === "true")
        : error("Choose True or False.");
    case "datetime": {
      const match = datetimePattern.exec(trimmed);
      return match &&
        Number(match[1]) >= 1 &&
        !Number.isNaN(Date.parse(trimmed))
        ? value(trimmed)
        : error("Use a time like 2026-12-08T09:30:00Z, with its offset.");
    }
    case "json": {
      let parsed: unknown;
      try {
        parsed = JSON.parse(trimmed);
      } catch {
        return error("Use valid JSON.");
      }
      return JSON.stringify(parsed).includes("\\u0000")
        ? error("JSON can't hold \\u0000.")
        : value(parsed);
    }
    case "enum":
      return (column.values ?? []).includes(trimmed)
        ? value(trimmed)
        : error("Choose one of the values.");
    case "file":
      return filePattern.test(trimmed)
        ? value(trimmed)
        : error("Use a file ID like fil_01jd8x3k9m2n4p5q6r7s8t9v0w.");
    case "relation":
    case "id":
      return uuidPattern.test(trimmed)
        ? value(trimmed)
        : error("Use an ID like 0193f4c2-8a1e-7b3c-9d2f-5e6a7b8c9d0e.");
    case "owner_id":
      return userIdPattern.test(trimmed)
        ? value(trimmed)
        : error("Use a user ID that starts with usr_.");
  }
}

/** A wire value as its field's text (the inverse of {@link readField}); `null` is the empty field. */
export function fieldText(column: ColumnModel, v: unknown): string {
  if (v === null || v === undefined) {
    return "";
  }
  if (kindOf(column) === "json") {
    return JSON.stringify(v, null, 2);
  }
  if (kindOf(column) === "file") {
    return fileLinkOf(v)?.id ?? "";
  }
  return typeof v === "string" ? v : String(v);
}

/** The current time in UTC as ISO 8601 with `Z`, for the "Now" button. */
export function nowText(): string {
  return new Date().toISOString();
}
