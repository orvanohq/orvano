import type { UsageHour } from "@orvano/management";

import { chartTime, formatDate } from "@/lib/time";

import type { UsageWindow } from "./usage";

/** One bar of the chart: an hour (24 hours) or a local date (7 days). */
export type UsageBar = {
  key: string;
  start: Date;
  requests: number;
  errors: number;
  /** A day the window covers only in part: the first and last of the 7 day view. */
  partial: boolean;
  /** The short axis text, or `null` for a bar without a label. */
  axis: string | null;
  /** The bar's time in words, for the tooltip and the hidden table. */
  title: string;
};

function localDateKey(date: Date): string {
  return `${date.getFullYear()}-${date.getMonth() + 1}-${date.getDate()}`;
}

/**
 * The chart's bars (spec 0084, AC-13): one per hour for 24 hours, labelled every 6th; for 7 days the hourly buckets
 * summed by the browser's local date of each bucket's start, so 168 hours give up to 8 bars, a daylight saving day sums
 * 23 or 25 hours, and the first and last day are partial unless the window starts at local midnight or ends at 23:00.
 */
export function usageBars(
  hours: readonly UsageHour[],
  window: UsageWindow,
  now: number = Date.now(),
): UsageBar[] {
  if (window === "24h") {
    return hours.map((hour, index) => {
      const start = new Date(hour.at);
      return {
        key: hour.at,
        start,
        requests: hour.requests,
        errors: hour.errors,
        partial: false,
        axis: index % 6 === 0 ? chartTime.hour(start) : null,
        title: formatDate(start, now),
      };
    });
  }
  const days: UsageBar[] = [];
  for (const hour of hours) {
    const start = new Date(hour.at);
    const key = localDateKey(start);
    const last = days.at(-1);
    if (last && last.key === key) {
      last.requests += hour.requests;
      last.errors += hour.errors;
    } else {
      days.push({
        key,
        start,
        requests: hour.requests,
        errors: hour.errors,
        partial: false,
        axis: chartTime.day(start),
        title: chartTime.dayName(start),
      });
    }
  }
  const first = days[0];
  const lastHour = hours.at(-1);
  if (first && first.start.getHours() !== 0) {
    first.partial = true;
  }
  const lastDay = days.at(-1);
  if (lastDay && lastHour && new Date(lastHour.at).getHours() !== 23) {
    lastDay.partial = true;
  }
  return days;
}
