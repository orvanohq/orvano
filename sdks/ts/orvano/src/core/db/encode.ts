// The filter value encoding of spec 0036 (AC-14), the same in the Dart SDK: strings always quoted, integers as plain
// digits, booleans bare, dates in UTC with six fraction digits.

/** A value a filter may compare with. `null` is never one: use `isNull`. */
export type FilterValue = string | number | bigint | boolean | Date;

/** A double quoted string with `\` and `"` escaped, which the Rows API grammar always reads as text. */
export function quote(value: string): string {
  return `"${value.replace(/\\/g, "\\\\").replace(/"/g, '\\"')}"`;
}

/** `date` in UTC as `yyyy-MM-ddTHH:mm:ss.ffffffZ`, the form the server answers. */
export function encodeDate(date: Date): string {
  const time = date.getTime();
  if (Number.isNaN(time)) {
    throw new TypeError("An invalid Date cannot be a filter value.");
  }

  const year = date.getUTCFullYear();
  if (year < 1 || year > 9999) {
    throw new TypeError(
      `A filter date must fall in the years 0001 to 9999; got ${year}.`,
    );
  }

  const pad = (n: number, width = 2): string => String(n).padStart(width, "0");
  return (
    `${pad(year, 4)}-${pad(date.getUTCMonth() + 1)}-${pad(date.getUTCDate())}` +
    `T${pad(date.getUTCHours())}:${pad(date.getUTCMinutes())}:${pad(date.getUTCSeconds())}` +
    `.${pad(date.getUTCMilliseconds(), 3)}000Z`
  );
}

/** One filter value as the grammar takes it; throws a `TypeError` for a value that cannot be encoded. */
export function encodeValue(value: unknown): string {
  switch (typeof value) {
    case "string":
      return quote(value);
    case "bigint":
      return value.toString();
    case "number":
      if (!Number.isSafeInteger(value)) {
        throw new TypeError(
          `A number filter value must be a safe integer; got ${String(value)}. Send a decimal as a string.`,
        );
      }

      return value.toString();
    case "boolean":
      return value ? "true" : "false";
    default:
      if (value instanceof Date) {
        return quote(encodeDate(value));
      }

      throw new TypeError(
        value === null || value === undefined
          ? "null is never a filter value: use isNull(column)."
          : `A filter value is a string, a number, a bigint, a boolean or a Date; got ${typeof value}.`,
      );
  }
}

/** The values of an `in` condition: 1 or more, each encoded. */
export function encodeList(values: readonly unknown[]): string {
  if (values.length === 0) {
    throw new TypeError(
      "in needs at least one value: an empty list matches nothing.",
    );
  }

  return `(${values.map(encodeValue).join(",")})`;
}

/** The `select` as sent: whitespace dropped, since the grammar allows none. */
export function compactSelect(fields: string): string {
  return fields.replace(/\s+/g, "");
}
