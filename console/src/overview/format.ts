const full = new Intl.NumberFormat(undefined);
const compact = new Intl.NumberFormat(undefined, {
  notation: "compact",
  maximumFractionDigits: 1,
});

/** A count as a tile shows it (spec 0084, AC-12): compact above 9,999 (`18.2k`), the full number otherwise. */
export function formatCount(value: number): string {
  return value > 9_999 ? compact.format(value) : full.format(value);
}

/** The full number, for the accessible text of a compact figure. */
export function formatFull(value: number): string {
  return full.format(value);
}

/** A share as a percentage to one decimal: `2.5%`. */
export function formatShare(part: number, whole: number): string {
  return `${((part / whole) * 100).toFixed(1)}%`;
}
