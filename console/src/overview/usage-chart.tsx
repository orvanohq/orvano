import { useId, useRef, useState, type KeyboardEvent } from "react";

import type { UsageHour } from "@orvano/management";

import { EmptyLine } from "@/components/states/empty-line";
import { useNow } from "@/lib/time";

import { usageBars, type UsageBar } from "./chart";
import { formatCount, formatFull } from "./format";
import { windowLabels, type UsageWindow } from "./usage";

const height = 100;

function spoken(bar: UsageBar): string {
  return `${bar.title}${bar.partial ? " (part of the day)" : ""}: ${formatFull(bar.requests)} requests, ${formatFull(bar.errors)} errors`;
}

/**
 * "Requests and errors" (spec 0084, AC-13): a hand drawn SVG bar chart, errors drawn from each bar's base (they are part
 * of the requests, never stacked on top), a linear scale from 0 to the largest bar, token colours only. Hover or focus on
 * a bar shows its time and both counts; a visually hidden table holds the same rows for screen readers. The bars are one
 * tab stop (the newest bar first): the arrow keys, Home and End move between them.
 */
export function UsageChart({
  hours,
  window,
}: {
  hours: readonly UsageHour[];
  window: UsageWindow;
}) {
  const id = useId();
  const now = useNow();
  const [active, setActive] = useState<number | null>(null);
  const [current, setCurrent] = useState<number | null>(null);
  const barRefs = useRef<(SVGGElement | null)[]>([]);
  const bars = usageBars(hours, window, now);
  const focusable = Math.min(current ?? bars.length - 1, bars.length - 1);

  function move(event: KeyboardEvent<SVGGElement>, index: number) {
    const next =
      event.key === "ArrowRight" || event.key === "ArrowUp"
        ? index + 1
        : event.key === "ArrowLeft" || event.key === "ArrowDown"
          ? index - 1
          : event.key === "Home"
            ? 0
            : event.key === "End"
              ? bars.length - 1
              : null;
    if (next === null) {
      return;
    }
    event.preventDefault();
    const target = Math.max(0, Math.min(bars.length - 1, next));
    setCurrent(target);
    barRefs.current[target]?.focus();
  }
  const max = Math.max(0, ...bars.map((bar) => bar.requests));
  const shown = active === null ? null : bars[active];
  const unit = window === "24h" ? "hour" : "day";

  return (
    <section
      aria-labelledby={`${id}-title`}
      className="flex flex-col gap-3 rounded-lg border border-border bg-surface p-4 sm:p-6"
    >
      <div className="flex flex-wrap items-baseline justify-between gap-2">
        <h2 id={`${id}-title`} className="text-h2 text-ink">
          Requests and errors
        </h2>
        <p className="flex items-center gap-4 text-small text-ink-muted">
          <span className="inline-flex items-center gap-1.5">
            <span aria-hidden="true" className="size-2.5 rounded-xs bg-brand" />
            Requests
          </span>
          <span className="inline-flex items-center gap-1.5">
            <span
              aria-hidden="true"
              className="size-2.5 rounded-xs bg-danger"
            />
            Errors
          </span>
        </p>
      </div>
      {max === 0 ? (
        <EmptyLine>No requests in this window yet.</EmptyLine>
      ) : (
        <figure
          aria-describedby={`${id}-table`}
          className="m-0 flex flex-col gap-1"
        >
          <div className="flex items-end justify-between text-caption text-ink-muted tabular-nums">
            <span aria-hidden="true">{formatCount(max)}</span>
          </div>
          <div className="relative">
            <svg
              role="group"
              aria-label={`Bars, one per ${unit}`}
              viewBox={`0 0 ${bars.length * 10} ${height}`}
              preserveAspectRatio="none"
              className="block h-40 w-full overflow-visible"
              onMouseLeave={() => setActive(null)}
            >
              <line
                x1={0}
                x2={bars.length * 10}
                y1={height}
                y2={height}
                className="stroke-border"
                vectorEffect="non-scaling-stroke"
              />
              {bars.map((bar, index) => {
                const barHeight = (bar.requests / max) * height;
                const errorHeight = (bar.errors / max) * height;
                const x = index * 10;
                return (
                  <g
                    key={bar.key}
                    ref={(element) => {
                      barRefs.current[index] = element;
                    }}
                    tabIndex={index === focusable ? 0 : -1}
                    role="img"
                    aria-label={spoken(bar)}
                    className="cursor-default outline-none"
                    onMouseEnter={() => setActive(index)}
                    onFocus={() => {
                      setActive(index);
                      setCurrent(index);
                    }}
                    onKeyDown={(event) => move(event, index)}
                    onBlur={() => setActive(null)}
                  >
                    <rect
                      x={x}
                      y={0}
                      width={10}
                      height={height}
                      fill="transparent"
                    />
                    {bar.requests > 0 && (
                      <rect
                        x={x + 1.5}
                        y={height - barHeight}
                        width={7}
                        height={barHeight}
                        className={
                          active === index ? "fill-brand-hover" : "fill-brand"
                        }
                      />
                    )}
                    {bar.errors > 0 && (
                      <rect
                        x={x + 1.5}
                        y={height - errorHeight}
                        width={7}
                        height={errorHeight}
                        className="fill-danger"
                      />
                    )}
                    {active === index && (
                      <rect
                        x={x + 0.5}
                        y={0.5}
                        width={9}
                        height={height - 1}
                        fill="none"
                        className="stroke-ring"
                        strokeWidth={2}
                        vectorEffect="non-scaling-stroke"
                      />
                    )}
                  </g>
                );
              })}
            </svg>
            {shown && active !== null && (
              <div
                aria-hidden="true"
                className="pointer-events-none absolute -top-2 z-10 -translate-x-1/2 -translate-y-full rounded-md border border-border bg-surface px-2 py-1 text-caption whitespace-nowrap text-ink shadow-sm tabular-nums"
                style={{ left: `${((active + 0.5) / bars.length) * 100}%` }}
              >
                <span className="font-medium">{shown.title}</span>
                {shown.partial && " (part of the day)"}
                <br />
                {formatFull(shown.requests)} requests,{" "}
                {formatFull(shown.errors)} errors
              </div>
            )}
          </div>
          <div
            aria-hidden="true"
            className="grid text-caption text-ink-muted"
            style={{
              gridTemplateColumns: `repeat(${bars.length}, minmax(0, 1fr))`,
            }}
          >
            {bars.map((bar) => (
              <span
                key={bar.key}
                className="overflow-visible text-center whitespace-nowrap"
              >
                {bar.axis ?? ""}
              </span>
            ))}
          </div>
          <table id={`${id}-table`} className="sr-only">
            <caption>
              Requests and errors by {unit},{" "}
              {windowLabels[window].toLowerCase()}
            </caption>
            <thead>
              <tr>
                <th scope="col">Time</th>
                <th scope="col">Requests</th>
                <th scope="col">Errors</th>
              </tr>
            </thead>
            <tbody>
              {bars.map((bar) => (
                <tr key={bar.key}>
                  <th scope="row">
                    {bar.title}
                    {bar.partial && " (part of the day)"}
                  </th>
                  <td>{formatFull(bar.requests)}</td>
                  <td>{formatFull(bar.errors)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </figure>
      )}
    </section>
  );
}
