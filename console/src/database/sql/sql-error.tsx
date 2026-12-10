import { CircleAlert } from "lucide-react";

import { sqlProblem } from "./sql";

/** A refused or failed run (spec 0039, AC-22): a title per code, the problem's detail in monospace and its hint. */
export function SqlError({ error }: { error: unknown }) {
  const problem = sqlProblem(error);
  return (
    <div className="flex items-start gap-3 rounded-md border border-danger bg-danger-subtle p-3 text-small text-ink">
      <CircleAlert aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
      <div className="flex min-w-0 flex-1 flex-col gap-1">
        <p className="font-semibold">{problem.title}</p>
        {problem.detail && (
          <p className="font-mono text-mono-small break-words whitespace-pre-wrap">
            {problem.detail}
          </p>
        )}
        {problem.hint && <p>{problem.hint}</p>}
      </div>
    </div>
  );
}
