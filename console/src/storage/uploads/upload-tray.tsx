"use client";

import { ChevronDown, ChevronUp, X } from "lucide-react";
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef, useState } from "react";

import { sessionKey } from "@/auth/session";
import { Button } from "@/components/ui/button";

import { browseBucketKey } from "../files/browse";
import { formatBytes } from "../sizes";
import {
  abortAll,
  cancel,
  clearFinished,
  dismissStopped,
  isBusy,
  pause,
  resume,
  useUploads,
  type UploadItem,
  type UploadState,
} from "./queue";

const stateWords: Record<UploadState, string> = {
  waiting: "Waiting",
  uploading: "Uploading",
  paused: "Paused",
  failed: "Failed",
  cancelled: "Cancelled",
  done: "Done",
};

/** Folders refresh at most this often while uploads land (spec 0052, AC-15). */
const refreshGap = 5000;

function percentOf(item: UploadItem) {
  return item.size === 0 ? 100 : Math.floor((item.sent / item.size) * 100);
}

/** One upload: name, destination, size, progress and its state as text, with its actions. */
function UploadRow({ item }: { item: UploadItem }) {
  const percent = percentOf(item);
  const where = `${item.projectName} · ${item.bucket}`;
  const showBar = item.state === "uploading" || item.state === "paused";
  return (
    <li className="flex flex-col gap-1.5 border-b border-border px-3 py-2 last:border-b-0">
      <div className="flex items-start justify-between gap-2">
        <div className="min-w-0">
          <p
            className="truncate font-mono text-mono-small text-ink"
            title={item.name}
          >
            {item.name}
          </p>
          <p className="truncate text-caption text-ink-muted">
            {where} · {formatBytes(item.size)}
          </p>
        </div>
        <p className="shrink-0 text-caption font-semibold text-ink">
          {stateWords[item.state]}
          {item.state === "uploading" && item.tus ? ` ${percent}%` : ""}
        </p>
      </div>
      {showBar &&
        (item.tus ? (
          <div
            role="progressbar"
            aria-label={`Upload of ${item.name}`}
            aria-valuemin={0}
            aria-valuemax={100}
            aria-valuenow={percent}
            aria-valuetext={`${percent}%`}
            className="h-1.5 overflow-hidden rounded-full bg-surface-subtle"
          >
            <div className="h-full bg-brand" style={{ width: `${percent}%` }} />
          </div>
        ) : (
          <div
            role="progressbar"
            aria-label={`Upload of ${item.name}`}
            className="h-1.5 overflow-hidden rounded-full bg-surface-subtle"
          >
            <div className="h-full w-1/3 animate-pulse bg-brand motion-reduce:animate-none" />
          </div>
        ))}
      {item.resumedAt !== null && item.state !== "cancelled" && (
        <p className="text-caption text-ink-muted">
          Resumed at {item.resumedAt}%
        </p>
      )}
      {item.problem && (
        <p className="text-caption text-danger-ink">{item.problem}</p>
      )}
      <div className="flex gap-1 empty:hidden">
        {item.state === "uploading" && item.tus && (
          <Button
            size="sm"
            variant="ghost"
            onClick={() => pause(item.id)}
            aria-label={`Pause ${item.name}`}
          >
            Pause
          </Button>
        )}
        {item.state === "paused" && (
          <Button
            size="sm"
            variant="ghost"
            onClick={() => resume(item.id)}
            aria-label={`Resume ${item.name}`}
          >
            Resume
          </Button>
        )}
        {item.state === "failed" &&
          !item.problem?.includes("over the bucket's limit") && (
            <Button
              size="sm"
              variant="ghost"
              onClick={() => resume(item.id)}
              aria-label={`Retry ${item.name}`}
            >
              Retry
            </Button>
          )}
        {item.state !== "done" && item.state !== "cancelled" && (
          <Button
            size="sm"
            variant="ghost"
            onClick={() => cancel(item.id)}
            aria-label={`Cancel ${item.name}`}
          >
            Cancel
          </Button>
        )}
      </div>
    </li>
  );
}

function summaryOf(items: readonly UploadItem[]) {
  const count = (state: UploadState) =>
    items.filter((i) => i.state === state).length;
  const parts: string[] = [];
  for (const [state, word] of [
    ["uploading", "uploading"],
    ["waiting", "waiting"],
    ["paused", "paused"],
    ["failed", "failed"],
    ["done", "done"],
    ["cancelled", "cancelled"],
  ] as const) {
    const n = count(state);
    if (n > 0) {
      parts.push(`${n} ${word}`);
    }
  }
  return parts.join(", ");
}

/**
 * The upload tray (spec 0052, AC-15 to AC-17, AC-22): fixed at the bottom right of every project page, collapsible to
 * one line; it refreshes the folders files land in, asks before a reload drops a running upload, aborts everything on
 * sign out, and holds the one polite live region that announces ends.
 */
export function UploadTray() {
  const { items, announcement, stopped, notices, landed } = useUploads();
  const [open, setOpen] = useState(true);
  const client = useQueryClient();
  const busy = isBusy(items);

  // Refresh the folders files landed in: at most every 5 seconds while they land, and once more when the queue drains.
  const lastRefresh = useRef(0);
  const timer = useRef<number | undefined>(undefined);
  const latest = useRef(items);
  useEffect(() => {
    latest.current = items;
  }, [items]);
  useEffect(() => {
    if (landed === 0) {
      return;
    }
    const refresh = () => {
      lastRefresh.current = Date.now();
      timer.current = undefined;
      const seen = new Set<string>();
      for (const item of latest.current) {
        const key = `${item.project}\n${item.bucket}`;
        if (item.state === "done" && !seen.has(key)) {
          seen.add(key);
          void client.invalidateQueries({
            queryKey: browseBucketKey(item.project, item.bucket),
            refetchType: "active",
          });
        }
      }
    };
    const wait = refreshGap - (Date.now() - lastRefresh.current);
    if (wait <= 0) {
      refresh();
    } else if (timer.current === undefined) {
      timer.current = window.setTimeout(refresh, wait);
    }
  }, [landed, client]);
  useEffect(() => {
    if (!busy && landed > 0) {
      window.clearTimeout(timer.current);
      timer.current = undefined;
      lastRefresh.current = 0;
      const seen = new Set<string>();
      for (const item of latest.current) {
        const key = `${item.project}\n${item.bucket}`;
        if (item.state === "done" && !seen.has(key)) {
          seen.add(key);
          void client.invalidateQueries({
            queryKey: browseBucketKey(item.project, item.bucket),
            refetchType: "active",
          });
        }
      }
    }
  }, [busy, landed, client]);

  // Reloading or closing the tab asks first while an upload runs (moving inside the console does not stop them).
  useEffect(() => {
    if (!busy) {
      return;
    }
    const ask = (event: BeforeUnloadEvent) => {
      event.preventDefault();
    };
    window.addEventListener("beforeunload", ask);
    return () => window.removeEventListener("beforeunload", ask);
  }, [busy]);

  // Signing out (the session read reset or refused) aborts every upload and empties the queue.
  useEffect(
    () =>
      client.getQueryCache().subscribe((event) => {
        if (
          event.query.queryKey[0] === sessionKey[0] &&
          event.query.state.data === undefined &&
          event.type === "updated"
        ) {
          abortAll();
        }
      }),
    [client],
  );

  const finished = items.some(
    (i) => i.state === "done" || i.state === "cancelled",
  );
  const visible = items.length > 0 || stopped > 0;

  return (
    <>
      <div role="status" aria-live="polite" className="sr-only">
        {announcement}
      </div>
      {visible && (
        <section
          aria-labelledby="upload-tray-title"
          className="fixed right-4 bottom-4 z-40 flex w-96 max-w-[calc(100vw-2rem)] flex-col rounded-md border border-border bg-surface shadow-popover"
        >
          <div className="flex items-center gap-2 border-b border-border px-3 py-2">
            <h2
              id="upload-tray-title"
              className="text-small font-semibold text-ink"
            >
              Uploads
            </h2>
            <p className="min-w-0 flex-1 truncate text-caption text-ink-muted">
              {summaryOf(items)}
            </p>
            {finished && (
              <Button size="sm" variant="ghost" onClick={clearFinished}>
                Clear finished
              </Button>
            )}
            <Button
              size="icon-sm"
              variant="ghost"
              aria-expanded={open}
              aria-controls="upload-tray-body"
              aria-label={open ? "Collapse uploads" : "Expand uploads"}
              onClick={() => setOpen(!open)}
            >
              {open ? (
                <ChevronDown aria-hidden="true" />
              ) : (
                <ChevronUp aria-hidden="true" />
              )}
            </Button>
          </div>
          <div
            id="upload-tray-body"
            hidden={!open}
            className="max-h-80 overflow-y-auto"
          >
            {stopped > 0 && (
              <div className="flex items-start gap-2 border-b border-border bg-surface-subtle px-3 py-2">
                <p className="flex-1 text-caption text-ink">
                  {stopped === 1
                    ? "1 upload stopped when the page closed."
                    : `${stopped} uploads stopped when the page closed.`}{" "}
                  Drop the same files on the same folder to continue.
                </p>
                <Button
                  size="icon-sm"
                  variant="ghost"
                  aria-label="Dismiss the note about stopped uploads"
                  onClick={dismissStopped}
                >
                  <X aria-hidden="true" />
                </Button>
              </div>
            )}
            {notices.map((notice, i) => (
              <p
                key={i}
                className="border-b border-border px-3 py-2 text-caption text-ink"
              >
                {notice}
              </p>
            ))}
            {items.length > 0 && (
              <ul aria-label="Uploads">
                {items.map((item) => (
                  <UploadRow key={item.id} item={item} />
                ))}
              </ul>
            )}
          </div>
        </section>
      )}
    </>
  );
}
