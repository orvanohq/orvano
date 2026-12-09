import { formatCount, formatEstimate } from "./stats";

/** An estimated row count: the short form on screen, "about <n> rows" in full digits for screen readers (AC-2). */
export function Estimate({ count }: { count: number }) {
  return (
    <>
      <span aria-hidden="true">{formatEstimate(count)}</span>
      <span className="sr-only">about {formatCount(count)} rows</span>
    </>
  );
}
