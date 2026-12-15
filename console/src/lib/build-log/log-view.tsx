import { ArrowDown } from "lucide-react";
import { useLayoutEffect, useRef, useState } from "react";

import { LoadError } from "@/components/states/load-error";
import { Button } from "@/components/ui/button";
import { SafeText } from "@/functions/text";

import { maxLogLines, type BuildLog } from "./use-build-log";

/** A log line's stream in words. */
function streamText(stream: string): string {
  return stream === "stderr" ? "err" : stream === "system" ? "orvano" : "out";
}

/**
 * A followed build log (spec 0068, AC-6; spec 0090, AC-7): its state in a polite status line, the lines as escaped
 * text (`SafeText`), the view following the end until the person scrolls up, then **Jump to end**, the dropped and cut
 * notes, and Try again after the follow stopped.
 */
export function LogView({ log }: { log: BuildLog }) {
  const box = useRef<HTMLDivElement>(null);
  const [atEnd, setAtEnd] = useState(true);

  useLayoutEffect(() => {
    const el = box.current;
    if (el && atEnd) {
      el.scrollTop = el.scrollHeight;
    }
  }, [log.lines, atEnd]);

  const status = log.error
    ? "Stopped following: the log could not be read."
    : log.done
      ? "The build has finished."
      : "Following the build log.";

  return (
    <section
      className="flex min-h-0 flex-1 flex-col gap-2"
      aria-label="Build log"
    >
      <div className="flex items-center gap-2">
        <h3 className="flex-1 text-body-strong text-ink">Log</h3>
        <p role="status" className="text-small text-ink-muted">
          {status}
        </p>
        {!atEnd && (
          <Button
            variant="secondary"
            size="sm"
            onClick={() => {
              setAtEnd(true);
              box.current?.focus();
            }}
          >
            <ArrowDown aria-hidden="true" data-icon="inline-start" />
            Jump to end
          </Button>
        )}
      </div>
      {log.dropped > 0 && (
        <p className="text-small text-ink-muted">
          The first {log.dropped.toLocaleString()} lines are hidden; the sheet
          keeps the last {maxLogLines.toLocaleString()}.
        </p>
      )}
      <div
        ref={box}
        tabIndex={0}
        aria-label="Build log lines"
        onScroll={(event) => {
          const el = event.currentTarget;
          setAtEnd(el.scrollHeight - el.scrollTop - el.clientHeight < 24);
        }}
        className="min-h-48 flex-1 overflow-auto rounded-md border border-border bg-surface-subtle p-3 font-mono text-mono-small text-ink outline-none focus-visible:ring-2 focus-visible:ring-ring"
      >
        {log.lines.length === 0 ? (
          <p className="text-ink-muted">
            {log.done
              ? "The build wrote no log."
              : "Waiting for the first line…"}
          </p>
        ) : (
          <ol>
            {log.lines.map((line) => (
              <li
                key={line.seq}
                className="flex gap-3 whitespace-pre-wrap break-all"
              >
                <span className="w-12 shrink-0 text-ink-muted select-none">
                  {streamText(line.stream)}
                </span>
                <span
                  className={line.stream === "system" ? "italic" : undefined}
                >
                  <SafeText text={line.text} />
                </span>
              </li>
            ))}
          </ol>
        )}
      </div>
      {log.truncated && (
        <p className="text-small text-ink-muted">
          The log was cut at its size limit.
        </p>
      )}
      {Boolean(log.error) && <LoadError error={log.error} retry={log.retry} />}
    </section>
  );
}
