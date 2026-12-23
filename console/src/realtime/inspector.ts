import { useCallback, useEffect, useRef, useState } from "react";
import { OrvanoApiError } from "orvano";

import type { ProjectId, RealtimeInspectorEvent } from "@orvano/management";

import { problemLine } from "@/functions/problems";
import { management } from "@/lib/api/transport";

/** The most rows the list keeps; the oldest go first (spec 0050, AC-13). */
export const maxRows = 500;

/** At most this many reads in a row before the loop waits one interval, even when the server is behind. */
export const maxBurst = 5;

/** What the inspector is doing, shown as text in the one status region (AC-14). */
export type InspectorStatus =
  | "idle"
  | "starting"
  | "live"
  | "catching-up"
  | "paused"
  | "busy"
  | "expired"
  | "stopped"
  | "failed";

/** One row of the list: an event, or the divider where events were skipped. */
export type InspectorRow =
  | { kind: "event"; key: string; event: RealtimeInspectorEvent }
  | { kind: "gap"; key: string };

/** The Events select. */
export type EventKind = "all" | "created" | "updated" | "deleted" | "account";

/** The applied filters. */
export type InspectorFilter = { channel: string; events: EventKind };

const accountTypes = [
  "user.updated",
  "user.email_verified",
  "user.password_changed",
  "user.identity_linked",
  "user.identity_removed",
  "user_session.created",
  "user_session.ended",
];

/** The `types` the Events select sends, or undefined for every type. */
export function typesOf(kind: EventKind): string | undefined {
  switch (kind) {
    case "all":
      return undefined;
    case "account":
      return accountTypes.join(",");
    default:
      return `db.row.${kind},storage.file.${kind}`;
  }
}

function sleep(ms: number, signal: AbortSignal) {
  return new Promise<void>((resolve) => {
    const timer = setTimeout(resolve, ms);
    signal.addEventListener("abort", () => {
      clearTimeout(timer);
      resolve();
    });
  });
}

let gapCount = 0;

/**
 * The live event inspector's read loop (spec 0050, AC-13): Start opens a session (one audit row) and reads every
 * `poll_interval_ms`, at once while the server is behind (at most `maxBurst` reads in a row). Pause stops and keeps the
 * cursor; Resume reads on from it. Stop forgets it. Reading waits while the tab is hidden and ends with the page.
 */
export function useInspector(project: string) {
  const [status, setStatus] = useState<InspectorStatus>("idle");
  const [rows, setRows] = useState<InspectorRow[]>([]);
  const [dropped, setDropped] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  const [retryIn, setRetryIn] = useState<number | null>(null);
  const session = useRef<{ cursor: string; interval: number } | null>(null);
  const filter = useRef<InspectorFilter>({ channel: "", events: "all" });
  const running = useRef<AbortController | null>(null);

  const halt = useCallback(() => {
    running.current?.abort();
    running.current = null;
  }, []);

  const add = useCallback((events: RealtimeInspectorEvent[], gap: boolean) => {
    if (events.length === 0 && !gap) {
      return;
    }
    setRows((old) => {
      const fresh: InspectorRow[] = [...events]
        .reverse()
        .map((event) => ({ kind: "event", key: event.id, event }));
      if (gap) {
        gapCount += 1;
        fresh.push({ kind: "gap", key: `gap-${gapCount}` });
      }
      const next = [...fresh, ...old];
      if (next.length > maxRows) {
        setDropped(true);
        return next.slice(0, maxRows);
      }
      return next;
    });
  }, []);

  const loop = useCallback(
    async (controller: AbortController) => {
      const { signal } = controller;
      let burst = 0;
      while (!signal.aborted && session.current) {
        if (document.hidden) {
          await sleep(session.current.interval, signal);
          continue;
        }
        try {
          const { channel, events } = filter.current;
          const page = await management.realtimeInspector.read(
            {
              cursor: session.current.cursor,
              channel: channel || undefined,
              types: typesOf(events),
            },
            { signal, project: project as ProjectId },
          );
          if (signal.aborted || !session.current) {
            return;
          }
          session.current.cursor = page.cursor;
          add(page.events, page.gap);
          setRetryIn(null);
          if (!page.caught_up && burst < maxBurst) {
            burst += 1;
            setStatus("catching-up");
            continue;
          }
          burst = 0;
          setStatus("live");
          await sleep(session.current.interval, signal);
        } catch (error) {
          if (signal.aborted) {
            return;
          }
          if (error instanceof OrvanoApiError && error.status === 410) {
            session.current = null;
            setStatus("expired");
            return;
          }
          if (
            error instanceof OrvanoApiError &&
            (error.status === 503 || error.status === 429)
          ) {
            const seconds = error.retryAfter ?? 1;
            setRetryIn(seconds);
            setStatus("busy");
            await sleep(seconds * 1000, signal);
            continue;
          }
          session.current = null;
          setProblem(
            error instanceof OrvanoApiError
              ? problemLine(error)
              : "The inspector could not reach Orvano.",
          );
          setStatus("failed");
          return;
        }
      }
    },
    [add, project],
  );

  const run = useCallback(() => {
    halt();
    const controller = new AbortController();
    running.current = controller;
    void loop(controller);
  }, [halt, loop]);

  const start = useCallback(async () => {
    halt();
    setProblem(null);
    setRetryIn(null);
    setStatus("starting");
    try {
      const opened = await management.realtimeInspector.open({
        project: project as ProjectId,
      });
      if (!opened.cursor) {
        throw new Error("The server answered no cursor.");
      }
      session.current = {
        cursor: opened.cursor,
        interval: opened.poll_interval_ms,
      };
      setStatus("live");
      run();
    } catch (error) {
      session.current = null;
      setProblem(
        error instanceof OrvanoApiError
          ? problemLine(error)
          : "The inspector could not start.",
      );
      setStatus("failed");
    }
  }, [halt, project, run]);

  const pause = useCallback(() => {
    halt();
    setRetryIn(null);
    setStatus("paused");
  }, [halt]);

  const resume = useCallback(() => {
    if (session.current) {
      setStatus("live");
      run();
    }
  }, [run]);

  const stop = useCallback(() => {
    halt();
    session.current = null;
    setRetryIn(null);
    setStatus("stopped");
  }, [halt]);

  const clear = useCallback(() => {
    setRows([]);
    setDropped(false);
  }, []);

  const applyFilter = useCallback((next: InspectorFilter) => {
    filter.current = next;
    setRows([]);
    setDropped(false);
  }, []);

  // Leaving the page ends reading.
  useEffect(() => halt, [halt]);

  return {
    status,
    rows,
    dropped,
    problem,
    retryIn,
    start,
    pause,
    resume,
    stop,
    clear,
    applyFilter,
  };
}

/** The short summary of an event: the row or file ID, or the user ID. */
export function summaryOf(event: RealtimeInspectorEvent): string {
  const data = event.data;
  const row = data["row"];
  if (row && typeof row === "object" && "id" in row) {
    return String(row.id);
  }
  const file = data["file"];
  if (file && typeof file === "object" && "id" in file) {
    return String(file.id);
  }
  for (const key of ["file_id", "user_id"]) {
    const value = data[key];
    if (typeof value === "string") {
      return value;
    }
  }
  return "";
}

/** `HH:mm:ss.SSS` in the browser's time zone. */
export function clockTime(iso: string): string {
  const date = new Date(iso);
  const two = (n: number) => String(n).padStart(2, "0");
  return `${two(date.getHours())}:${two(date.getMinutes())}:${two(date.getSeconds())}.${String(date.getMilliseconds()).padStart(3, "0")}`;
}
