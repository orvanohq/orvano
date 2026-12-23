import { ArrowDown, Eraser, Pause, Play, Search, X } from "lucide-react";
import { Link, useRouter, useSearchParams } from "@/router/navigation";
import { useId, useLayoutEffect, useRef, useState } from "react";

import type { FunctionId, LogEntry } from "@orvano/management";

import { CopyButton } from "@/components/copy-button";
import { Button } from "@/components/ui/button";
import { Field, FieldLabel } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import {
  levelLabels,
  logLevels,
  maxEntries,
  readLevel,
  useLogFollow,
  type FollowState,
} from "@/logs/follow";
import { defaultFilters, filtersQuery } from "@/logs/filters";
import { functionsNav, serviceNav } from "@/shell/nav";

import { FunctionPage, type FunctionTabProps } from "../function-page";
import { problemText } from "../problems";
import { functionHref, runHref } from "../routes";
import { FieldsToggle } from "../runs/fields-toggle";
import { SelectFilter } from "../select-filter";
import { formatLogTime } from "@/lib/time";

import { SafeText } from "../text";

/** The Logs tab (spec 0068, AC-10): the function's live log. Every role reads it. */
export function LogsTab() {
  return <FunctionPage>{(props) => <Logs {...props} />}</FunctionPage>;
}

/** The longest search text the API takes. */
const maxSearch = 200;

function Logs({ project, fn }: FunctionTabProps) {
  const params = useSearchParams();
  const router = useRouter();
  const { level, dropped } = readLevel(params.get("level"));
  const rawQ = params.get("q");
  const q = rawQ && rawQ.length <= maxSearch ? rawQ : null;

  const go = (next: { level?: string | null; q?: string | null }) =>
    router.replace(
      functionHref(functionsNav.logs.route, project, fn.name, {
        level: (next.level === undefined ? level : next.level) ?? undefined,
        q: (next.q === undefined ? q : next.q) ?? undefined,
      }),
      { scroll: false },
    );

  return (
    <div className="flex flex-col gap-4">
      <div className="flex flex-wrap items-end gap-4">
        <SelectFilter
          label="Level"
          value={level}
          options={logLevels}
          labels={levelLabels}
          allLabel="All"
          onChange={(next) => go({ level: next })}
        />
        <SearchForm
          value={q ?? ""}
          onSearch={(text) => go({ q: text || null })}
        />
        <Link
          href={`${serviceNav.logs.route}?${filtersQuery(project, {
            ...defaultFilters,
            function: fn.id as FunctionId,
            level,
            q,
            live: true,
          })}`}
          className="mb-2 text-brand-ink underline underline-offset-2"
        >
          Open in Logs
        </Link>
      </div>
      {(dropped || (rawQ && !q)) && (
        <p
          role="status"
          className="rounded-md border border-warning bg-warning-subtle p-3 text-small text-ink"
        >
          The page address had a filter the log cannot use (
          {[dropped, rawQ && !q ? "a search over 200 characters" : null]
            .filter(Boolean)
            .join(", ")}
          ), so it was left out.
        </p>
      )}
      <FollowView
        key={`${level ?? ""}|${q ?? ""}`}
        project={project}
        name={fn.name}
        fn={fn.id as FunctionId}
        level={level}
        q={q}
      />
    </div>
  );
}

function SearchForm({
  value,
  onSearch,
}: {
  value: string;
  onSearch: (text: string) => void;
}) {
  const id = useId();
  const [text, setText] = useState(value);
  const [shown, setShown] = useState(value);
  // Another search (Back, a link) shows in the field; the field stays, so it keeps focus.
  if (shown !== value) {
    setShown(value);
    setText(value);
  }
  return (
    <form
      role="search"
      className="flex items-end gap-2"
      onSubmit={(event) => {
        event.preventDefault();
        onSearch(text.trim());
      }}
    >
      <Field className="w-72">
        <FieldLabel htmlFor={id}>Search messages</FieldLabel>
        <Input
          id={id}
          type="search"
          value={text}
          maxLength={maxSearch}
          autoComplete="off"
          onChange={(event) => setText(event.target.value)}
        />
      </Field>
      <Button type="submit" variant="secondary">
        <Search aria-hidden="true" data-icon="inline-start" />
        Search
      </Button>
      {value && (
        <Button
          type="button"
          variant="ghost"
          onClick={() => {
            setText("");
            onSearch("");
          }}
        >
          <X aria-hidden="true" data-icon="inline-start" />
          Clear search
        </Button>
      )}
    </form>
  );
}

const stateText: Record<FollowState, string> = {
  following: "Following",
  paused: "Paused",
  waiting: "Waiting",
  stopped: "Stopped",
};

function FollowView({
  project,
  name,
  fn,
  level,
  q,
}: {
  project: string;
  name: string;
  fn: FunctionId;
  level: (typeof logLevels)[number] | null;
  q: string | null;
}) {
  const follow = useLogFollow(project, {
    function: fn,
    level: level ?? undefined,
    q: q ?? undefined,
  });
  const { view } = follow;
  const box = useRef<HTMLOListElement>(null);
  const [atEnd, setAtEnd] = useState(true);
  const paused = view.state === "paused";

  useLayoutEffect(() => {
    const el = box.current;
    if (el && atEnd) {
      el.scrollTop = el.scrollHeight;
    }
  }, [view.entries, atEnd]);

  const problem = view.state === "stopped" ? problemText(view.error) : null;

  return (
    <section aria-label="Live log" className="flex flex-col gap-2">
      <div className="flex flex-wrap items-center gap-2">
        {paused ? (
          <Button variant="secondary" size="sm" onClick={follow.resume}>
            <Play aria-hidden="true" data-icon="inline-start" />
            Resume
          </Button>
        ) : (
          <Button
            variant="secondary"
            size="sm"
            disabled={view.state === "stopped"}
            onClick={follow.pause}
          >
            <Pause aria-hidden="true" data-icon="inline-start" />
            Pause
          </Button>
        )}
        <Button variant="ghost" size="sm" onClick={follow.clear}>
          <Eraser aria-hidden="true" data-icon="inline-start" />
          Clear
        </Button>
        {!atEnd && (
          <Button
            variant="ghost"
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
        <p role="status" className="ml-auto text-small text-ink">
          {stateText[view.state]}
        </p>
      </div>
      {view.gap && (
        <p className="text-small text-ink-muted">
          The log was paused for over an hour: entries older than the
          server&apos;s last hour were not fetched.
        </p>
      )}
      {view.overflow && (
        <p className="text-small text-ink-muted">
          More entries arrived than the view can follow; the newest are shown.
        </p>
      )}
      {view.dropped > 0 && (
        <p className="text-small text-ink-muted">
          {view.dropped.toLocaleString()} older entries were removed from view;
          it keeps the newest {maxEntries.toLocaleString()}.
        </p>
      )}
      {problem && (
        <div
          role="alert"
          className="flex flex-col items-start gap-2 rounded-md border border-danger bg-danger-subtle p-3 text-body text-ink"
        >
          <p className="font-semibold">{problem.title}</p>
          {problem.body && <p>{problem.body}</p>}
          <Button variant="secondary" size="sm" onClick={follow.retry}>
            Try again
          </Button>
        </div>
      )}
      <ol
        ref={box}
        tabIndex={0}
        aria-label="Function log"
        onScroll={(event) => {
          const el = event.currentTarget;
          setAtEnd(el.scrollHeight - el.scrollTop - el.clientHeight < 24);
        }}
        className="flex h-[32rem] flex-col divide-y divide-border overflow-auto rounded-md border border-border font-mono text-mono-small outline-none focus-visible:ring-2 focus-visible:ring-ring"
      >
        {view.entries.length === 0 ? (
          <li className="p-3 text-ink-muted">
            {q || level
              ? "No entry of the last hour matches these filters yet."
              : `No log entry of ${name} in the last hour yet. New ones show here as they arrive.`}
          </li>
        ) : (
          view.entries.map((entry) => (
            <Entry key={entry.id} project={project} name={name} entry={entry} />
          ))
        )}
      </ol>
    </section>
  );
}

const serviceLabels: Record<string, string> = {
  api: "api",
  functions: "function",
  logs: "logs",
};

function Entry({
  project,
  name,
  entry,
}: {
  project: string;
  name: string;
  entry: LogEntry;
}) {
  return (
    <li className="flex flex-col gap-1 p-2">
      <div className="flex flex-wrap items-center gap-x-3 text-ink-muted">
        <time dateTime={entry.at}>{formatLogTime(entry.at)}</time>
        <span>{entry.level}</span>
        <span>{serviceLabels[entry.service] ?? entry.service}</span>
        {entry.stream && <span>{entry.stream}</span>}
        {entry.run_id && (
          <Link
            href={runHref(project, name, entry.run_id)}
            className="text-brand-ink underline underline-offset-2"
            aria-label={`Run ${entry.run_id}`}
          >
            {entry.run_id}
          </Link>
        )}
        {entry.request_id && (
          <span className="inline-flex items-center gap-1">
            {entry.request_id}
            <CopyButton
              value={entry.request_id}
              label={`Copy the request ID ${entry.request_id}`}
            />
          </span>
        )}
      </div>
      <p className="whitespace-pre-wrap break-all text-ink">
        <SafeText text={entry.message} />
      </p>
      {entry.fields && <FieldsToggle fields={entry.fields} />}
    </li>
  );
}
