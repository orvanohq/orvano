"use client";

import { Check, Copy } from "lucide-react";
import { useEffect, useState } from "react";

import { Button } from "@/components/ui/button";
import { cn } from "@/lib/utils";

/**
 * A migration's SQL, numbered in run order (spec 0034, AC-9), in a labelled region that is always a tab stop so a long
 * plan scrolls from the keyboard; the statement that failed (`failed`, counted from 0) is marked in words too.
 */
export function SqlBlock({
  statements,
  failed,
  label = "SQL statements",
}: {
  statements: readonly string[];
  failed?: number | null;
  label?: string;
}) {
  const [copy, setCopy] = useState<"idle" | "copied" | "failed">("idle");

  useEffect(() => {
    if (copy === "idle") {
      return;
    }
    const timer = window.setTimeout(() => setCopy("idle"), 2000);
    return () => window.clearTimeout(timer);
  }, [copy]);

  const copyAll = async () => {
    try {
      await navigator.clipboard.writeText(
        statements.map((s) => `${s};`).join("\n\n"),
      );
      setCopy("copied");
    } catch {
      setCopy("failed");
    }
  };

  return (
    <figure className="rounded-md border border-border bg-surface-subtle">
      <figcaption className="flex h-9 items-center justify-between border-b border-border pr-1 pl-3">
        <span className="text-xs text-ink-muted">
          SQL · {statements.length}{" "}
          {statements.length === 1 ? "statement" : "statements"}
        </span>
        <Button
          variant="ghost"
          size="sm"
          onClick={copyAll}
          className="text-ink-muted hover:text-ink"
        >
          {copy === "copied" ? (
            <Check aria-hidden="true" data-icon="inline-start" />
          ) : (
            <Copy aria-hidden="true" data-icon="inline-start" />
          )}
          {copy === "failed" ? "Copy failed" : "Copy SQL"}
        </Button>
      </figcaption>
      <div
        role="region"
        aria-label={label}
        tabIndex={0}
        className="max-h-80 overflow-auto rounded-b-md outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-inset"
      >
        <ol className="flex flex-col py-1">
          {statements.map((statement, index) => {
            const isFailed = failed === index;
            return (
              <li
                key={index}
                data-failed={isFailed ? true : undefined}
                className={cn(
                  "flex gap-3 px-3 py-1",
                  isFailed && "border-l-2 border-danger bg-danger-subtle",
                )}
              >
                <span
                  aria-hidden="true"
                  className="w-6 shrink-0 text-right font-mono text-mono-small text-ink-muted select-none"
                >
                  {index + 1}
                </span>
                <span className="sr-only">
                  Statement {index + 1}
                  {isFailed ? ", failed" : ""}:
                </span>
                <pre className="min-w-0 font-mono text-mono-small whitespace-pre-wrap break-all text-ink">
                  {statement}
                </pre>
                {isFailed && (
                  <span className="ml-auto shrink-0 text-caption font-medium text-ink">
                    Failed
                  </span>
                )}
              </li>
            );
          })}
        </ol>
      </div>
      <span role="status" aria-live="polite" className="sr-only">
        {copy === "copied" ? "Copied" : copy === "failed" ? "Copy failed" : ""}
      </span>
    </figure>
  );
}
