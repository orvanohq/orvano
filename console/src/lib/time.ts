import { useSyncExternalStore } from "react";

/**
 * One way to show a time (spec 0074, AC-26). Under 24 hours either side of now the text is relative ("3 minutes ago",
 * "in 5 minutes", "now") through `Intl.RelativeTimeFormat` in the browser's locale; otherwise it is a short date with
 * a 24 hour time ("Nov 27, 14:02"), with the year when it is not the current one. `<When>` (`src/components/when.tsx`)
 * draws it; strings that cannot hold an element (a confirm sentence, an accessible name) call `formatWhen` directly.
 * Log and build log timestamps are the exception: they stay absolute to the millisecond.
 */

const minute = 60_000;
const hour = 60 * minute;
const day = 24 * hour;

/** Accepts the API's ISO strings, epoch milliseconds or a `Date`. */
export type TimeValue = string | number | Date;

export function toDate(value: TimeValue): Date {
  return value instanceof Date ? value : new Date(value);
}

/** The text for `value` seen at `now` (epoch milliseconds). */
export function formatWhen(value: TimeValue, now: number): string {
  const date = toDate(value);
  const at = date.getTime();
  if (Number.isNaN(at)) {
    return "";
  }
  const diff = at - now;
  const size = Math.abs(diff);
  if (size < day) {
    const relative = new Intl.RelativeTimeFormat(undefined, {
      numeric: "auto",
    });
    // The last minute reads "just now", as the console's sentences use it ("The app registered just now").
    if (size < minute) {
      return diff <= 0 ? "just now" : relative.format(0, "second");
    }
    // Rounded, as people say it: 2 minutes 50 seconds ago reads "3 minutes ago".
    const minutes = Math.round(diff / minute);
    if (Math.abs(minutes) < 60) {
      return relative.format(minutes, "minute");
    }
    return relative.format(Math.round(diff / hour), "hour");
  }
  return formatDate(date, now);
}

const clock = new Intl.DateTimeFormat(undefined, {
  hour: "2-digit",
  minute: "2-digit",
  hourCycle: "h23",
});

/** The absolute form: a short date and a 24 hour time, with the year when it is not the year of `now`. */
export function formatDate(value: TimeValue, now: number = Date.now()): string {
  const date = toDate(value);
  const sameYear = date.getFullYear() === new Date(now).getFullYear();
  const day = new Intl.DateTimeFormat(undefined, {
    year: sameYear ? undefined : "numeric",
    month: "short",
    day: "numeric",
  });
  // Joined here: browsers disagree on the word between a date and a time ("Dec 1, 10:00", "Dec 1 at 10:00").
  return `${day.format(date)}, ${clock.format(date)}`;
}

/** The exact time for a tooltip: the full ISO 8601 time in UTC. */
export function formatExact(value: TimeValue): string {
  const date = toDate(value);
  return Number.isNaN(date.getTime()) ? "" : date.toISOString();
}

// One shared clock: every `<When>` on the page reads the same `now`, moved on by one 60 second interval that runs only
// while something listens.
let now = Date.now();
const listeners = new Set<() => void>();
let timer: ReturnType<typeof setInterval> | undefined;

function tick() {
  now = Date.now();
  for (const listener of listeners) {
    listener();
  }
}

function subscribe(listener: () => void) {
  if (listeners.size === 0) {
    // React reads the snapshot again after subscribing, so a clock that slept while nothing listened catches up here.
    now = Date.now();
    timer = setInterval(tick, minute);
  }
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
    if (listeners.size === 0) {
      clearInterval(timer);
      timer = undefined;
    }
  };
}

const snapshot = () => now;

/** Now, in epoch milliseconds, refreshed every 60 seconds for every reader at once. */
export function useNow(): number {
  return useSyncExternalStore(subscribe, snapshot, snapshot);
}

/** The text for `value`, kept current by the shared clock. */
export function useWhen(value: TimeValue): string {
  return formatWhen(value, useNow());
}

/** The text for `value` now, for a string that cannot hold `<When>` (a confirm sentence, an accessible name). */
export function whenText(value: TimeValue): string {
  return formatWhen(value, Date.now());
}

const logTime = new Intl.DateTimeFormat("en-GB", {
  month: "short",
  day: "numeric",
  hour: "2-digit",
  minute: "2-digit",
  second: "2-digit",
  fractionalSecondDigits: 3,
});

/**
 * A log or build log line's time: absolute to the millisecond in the browser's zone ("14 Dec, 09:41:07.123"), the one
 * exception to `<When>` (spec 0074, AC-26). Show it in mono.
 */
export function formatLogTime(value: TimeValue): string {
  return logTime.format(toDate(value));
}

/** The same time in UTC to the second, for a log line's title and a sheet's exact line: "2026-12-02 08:41:07 UTC". */
export function formatUtc(value: TimeValue): string {
  const date = toDate(value);
  return Number.isNaN(date.getTime())
    ? ""
    : `${date.toISOString().slice(0, 19).replace("T", " ")} UTC`;
}

const hourLabel = new Intl.DateTimeFormat(undefined, {
  hour: "2-digit",
  minute: "2-digit",
  hourCycle: "h23",
});
const dayLabel = new Intl.DateTimeFormat(undefined, {
  weekday: "short",
  day: "numeric",
});
const dayName = new Intl.DateTimeFormat(undefined, {
  weekday: "long",
  month: "short",
  day: "numeric",
});

/**
 * A chart's axis and day texts (spec 0084, AC-13), the second exception to `<When>`: an hour bar's short label
 * ("14:00"), a day bar's ("Mon 14") and a day's name ("Monday, Dec 14"), in the browser's zone.
 */
export const chartTime = {
  hour: (value: TimeValue) => hourLabel.format(toDate(value)),
  day: (value: TimeValue) => dayLabel.format(toDate(value)),
  dayName: (value: TimeValue) => dayName.format(toDate(value)),
};
