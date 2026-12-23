import { ReadOnlyNote } from "@/components/read-only-note";
import { Loader2, Play, Square } from "lucide-react";
import { useEffect, useRef, useState, type KeyboardEvent } from "react";

import type { DbSqlResult } from "@orvano/management";
import type { FieldProblem } from "orvano";

import { hasRole } from "@/auth/roles";
import { useSession } from "@/auth/session";
import { Button } from "@/components/ui/button";
import {
  Field,
  FieldDescription,
  FieldError,
  FieldLabel,
} from "@/components/ui/field";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import { Textarea } from "@/components/ui/textarea";
import { useGuardedProjectId } from "@/shell/project-guard";

import { useDatabaseName } from "../database-name";

import { ResultsGrid } from "./results-grid";
import {
  defaultRowLimit,
  isFieldProblem,
  readSaved,
  resultSummary,
  rowLimits,
  runSql,
  saveDelayMs,
  writeSaved,
  type RowLimit,
} from "./sql";
import { SqlError } from "./sql-error";
import { Loading } from "@/components/states/loading";

/**
 * The SQL console (spec 0039, AC-20 to AC-23): one read only query at a time for developers and admins, a note for
 * viewers, and a loading line while the role loads. It runs in the open database (spec 0094, AC-26). The console is
 * keyed by project and database, so a change of either starts it afresh (no result, that database's saved text) and
 * aborts a running request.
 */
export function SqlPage() {
  const project = useGuardedProjectId();
  const database = useDatabaseName();
  const session = useSession();

  return (
    <div className="flex flex-col gap-4">
      <header className="flex flex-col">
        <p className="text-caption font-medium text-ink-muted">Database</p>
        <h1 tabIndex={-1} className="text-h1 font-medium text-ink outline-none">
          SQL console
        </h1>
        <p className="text-body text-ink-muted">
          Run one read only query (<code className="font-mono">SELECT</code>,{" "}
          <code className="font-mono">WITH</code>,{" "}
          <code className="font-mono">VALUES</code> or{" "}
          <code className="font-mono">TABLE</code>) on the tables of the{" "}
          <span className="font-mono text-mono text-ink">{database}</span>{" "}
          database. It cannot change data and stops after a few seconds.
        </p>
      </header>
      {session === undefined ? (
        <Loading thing="your role" />
      ) : hasRole(session.role, "developer") ? (
        <SqlConsole
          key={`${project}:${database}`}
          project={project}
          database={database}
        />
      ) : (
        <ReadOnlyNote text="Only developers and admins can run SQL in the console." />
      )}
    </div>
  );
}

/** What the result area shows. */
type Outcome =
  | { kind: "none" }
  | { kind: "result"; result: DbSqlResult }
  | { kind: "error"; error: unknown }
  | { kind: "stopped" };

const editorId = "sql-query";
const helpId = "sql-query-help";
const errorId = "sql-query-error";

function SqlConsole({
  project,
  database,
}: {
  project: string;
  database: string;
}) {
  // The page renders only after hydration (the project guard), so storage can be read on the first render.
  const [text, setText] = useState(() => readSaved(project, database));
  const [rowLimit, setRowLimit] = useState<RowLimit>(defaultRowLimit);
  const [running, setRunning] = useState(false);
  const [outcome, setOutcome] = useState<Outcome>({ kind: "none" });
  const [empty, setEmpty] = useState(false);
  const [fieldProblems, setFieldProblems] = useState<readonly FieldProblem[]>(
    [],
  );

  const editor = useRef<HTMLTextAreaElement>(null);
  const controller = useRef<AbortController | null>(null);
  const pendingSave = useRef<{ timer: number; text: string } | null>(null);

  // Leaving the page (or the project) aborts a running request and saves text still waiting for its timer.
  useEffect(
    () => () => {
      controller.current?.abort();
      controller.current = null;
      const pending = pendingSave.current;
      if (pending) {
        window.clearTimeout(pending.timer);
        writeSaved(project, database, pending.text);
        pendingSave.current = null;
      }
    },
    [project, database],
  );

  const change = (next: string) => {
    setText(next);
    if (empty && next.trim() !== "") {
      setEmpty(false);
    }
    if (pendingSave.current) {
      window.clearTimeout(pendingSave.current.timer);
    }
    pendingSave.current = {
      text: next,
      timer: window.setTimeout(() => {
        pendingSave.current = null;
        writeSaved(project, database, next);
      }, saveDelayMs),
    };
  };

  /** Focus stays in the editor after a run, unless the person has moved it somewhere else meanwhile. */
  const keepFocus = () => {
    const active = document.activeElement;
    if (
      active === null ||
      active === document.body ||
      (active instanceof HTMLElement && active.dataset.sqlControl === "true")
    ) {
      editor.current?.focus();
    }
  };

  const run = async () => {
    if (controller.current) {
      return;
    }
    setFieldProblems([]);
    if (text.trim() === "") {
      setEmpty(true);
      editor.current?.focus();
      return;
    }
    setEmpty(false);
    const current = new AbortController();
    controller.current = current;
    setRunning(true);
    try {
      const result = await runSql(
        project,
        database,
        text,
        rowLimit,
        current.signal,
      );
      if (!current.signal.aborted) {
        setOutcome({ kind: "result", result });
      }
    } catch (error) {
      if (current.signal.aborted) {
        setOutcome({ kind: "stopped" });
      } else if (isFieldProblem(error)) {
        setOutcome({ kind: "none" });
        setFieldProblems(error.errors);
      } else {
        setOutcome({ kind: "error", error });
      }
    } finally {
      if (controller.current === current) {
        controller.current = null;
        setRunning(false);
        // After React has re-enabled the button and removed Stop.
        window.setTimeout(keepFocus, 0);
      }
    }
  };

  const stop = () => {
    controller.current?.abort();
  };

  const onKeyDown = (event: KeyboardEvent<HTMLTextAreaElement>) => {
    if (event.key === "Enter" && (event.ctrlKey || event.metaKey)) {
      event.preventDefault();
      if (!running) {
        void run();
      }
    }
  };

  const sqlInvalid =
    empty || fieldProblems.some((problem) => problem.field === "sql");
  const errorText = empty
    ? "Write a query first."
    : fieldProblems.length === 1
      ? fieldProblems[0]?.detail
      : null;

  return (
    <div className="flex flex-col gap-4">
      <Field data-invalid={sqlInvalid ? true : undefined}>
        <FieldLabel htmlFor={editorId}>Query</FieldLabel>
        <Textarea
          ref={editor}
          id={editorId}
          value={text}
          onChange={(event) => change(event.target.value)}
          onKeyDown={onKeyDown}
          spellCheck={false}
          autoCorrect="off"
          autoCapitalize="off"
          autoComplete="off"
          maxLength={100_000}
          rows={8}
          placeholder="SELECT * FROM posts LIMIT 10"
          aria-invalid={sqlInvalid ? true : undefined}
          aria-describedby={`${helpId} ${errorId}`}
          className="min-h-40 resize-y font-mono text-mono"
        />
        <FieldDescription id={helpId}>
          Press Ctrl+Enter (⌘+Enter on a Mac) to run the query.
        </FieldDescription>
        <FieldError id={errorId}>
          {errorText ??
            (fieldProblems.length > 1 ? (
              <ul className="ml-4 list-disc">
                {fieldProblems.map((problem, index) => (
                  <li key={index}>{problem.detail}</li>
                ))}
              </ul>
            ) : null)}
        </FieldError>
      </Field>

      <div className="flex flex-wrap items-center gap-3">
        <div className="flex items-center gap-2">
          <label htmlFor="sql-row-limit" className="text-small text-ink-muted">
            Row limit
          </label>
          <Select
            value={String(rowLimit)}
            onValueChange={(value) => setRowLimit(Number(value) as RowLimit)}
          >
            <SelectTrigger id="sql-row-limit" size="sm" className="w-24">
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              {rowLimits.map((limit) => (
                <SelectItem key={limit} value={String(limit)}>
                  {limit.toLocaleString("en-US")}
                </SelectItem>
              ))}
            </SelectContent>
          </Select>
        </div>
        <Button
          type="button"
          data-sql-control="true"
          disabled={running}
          onClick={() => void run()}
        >
          {running ? (
            <Loader2 aria-hidden="true" className="animate-spin" />
          ) : (
            <Play aria-hidden="true" />
          )}
          {running ? "Running…" : "Run query"}
        </Button>
        {running && (
          <Button
            type="button"
            variant="secondary"
            data-sql-control="true"
            onClick={stop}
          >
            <Square aria-hidden="true" />
            Stop
          </Button>
        )}
      </div>

      <section aria-label="Query result" className="flex flex-col gap-3">
        <p
          role="status"
          aria-live="polite"
          className="text-small text-ink-muted empty:hidden"
        >
          {outcome.kind === "result"
            ? resultSummary(outcome.result)
            : outcome.kind === "stopped"
              ? "Query stopped."
              : ""}
        </p>
        <div role="alert" className="empty:hidden">
          {outcome.kind === "error" && <SqlError error={outcome.error} />}
        </div>
        {outcome.kind === "result" ? (
          <ResultsGrid result={outcome.result} />
        ) : outcome.kind !== "error" ? (
          <p className="rounded-md border border-dashed border-border px-3 py-6 text-center text-small text-ink-muted">
            Run a query to see its rows here.
          </p>
        ) : null}
      </section>
    </div>
  );
}
