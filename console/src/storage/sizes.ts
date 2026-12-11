/** Byte units, 1,024 based (spec 0052, *Value sourcing*). */
export const units = [
  { unit: "KiB", bytes: 1024 },
  { unit: "MiB", bytes: 1024 ** 2 },
  { unit: "GiB", bytes: 1024 ** 3 },
] as const;

export type SizeUnit = (typeof units)[number]["unit"];

const steps = ["KiB", "MiB", "GiB", "TiB"] as const;

/** "1 byte", "512 bytes", "50 MiB", "1.5 GiB": at most one decimal, trailing zero dropped. */
export function formatBytes(bytes: number): string {
  if (bytes < 1024) {
    return bytes === 1 ? "1 byte" : `${bytes} bytes`;
  }
  let value = bytes;
  let step = -1;
  while (value >= 1024 && step < steps.length - 1) {
    value /= 1024;
    step += 1;
  }
  const text =
    value >= 100
      ? Math.round(value).toString()
      : (Math.round(value * 10) / 10).toString();
  return `${text} ${steps[step]}`;
}

/** The size in bytes and in readable units, for the file sheet: "26,214,400 bytes (25 MiB)". */
export function formatBytesLong(bytes: number): string {
  const exact = `${bytes.toLocaleString("en-US")} ${bytes === 1 ? "byte" : "bytes"}`;
  return bytes < 1024 ? exact : `${exact} (${formatBytes(bytes)})`;
}

/** A size as the largest whole unit it fills exactly, for the forms: 52428800 is 50 MiB, 1536 is 1.5 KiB. */
export function splitBytes(bytes: number): { amount: number; unit: SizeUnit } {
  for (const { unit, bytes: size } of [...units].reverse()) {
    if (bytes >= size && Number.isInteger((bytes / size) * 100)) {
      return { amount: bytes / size, unit };
    }
  }
  return { amount: bytes / 1024, unit: "KiB" };
}

/** The bytes for an amount and a unit; a whole number, or null when it is not one of at least 1. */
export function toBytes(amount: number, unit: SizeUnit): number | null {
  const size = units.find((u) => u.unit === unit)?.bytes ?? 1024;
  const bytes = amount * size;
  return Number.isFinite(bytes) && Number.isInteger(bytes) && bytes >= 1
    ? bytes
    : null;
}
