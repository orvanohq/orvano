"use client";

import { useSyncExternalStore } from "react";
import { OrvanoApiError, resumableThreshold } from "orvano";

import { tusSend, uploads } from "@/lib/api/transport";

import { formatBytes } from "../sizes";
import {
  findEntry,
  loadEntries,
  removeEntry,
  saveEntry,
  type ResumeKey,
} from "./resume";

/** An upload's state, shown as text in the tray (spec 0052, AC-15). */
export type UploadState =
  "waiting" | "uploading" | "paused" | "failed" | "cancelled" | "done";

export type UploadItem = {
  readonly id: number;
  readonly drop: number;
  readonly project: string;
  readonly projectName: string;
  readonly bucket: string;
  /** The folder it lands in, for the refresh. */
  readonly folder: string;
  /** The stored name: the folder plus the file's relative path. */
  readonly name: string;
  readonly size: number;
  /** Above 10 MiB: over tus, in chunks, with pause and resume. */
  readonly tus: boolean;
  readonly state: UploadState;
  readonly sent: number;
  readonly problem: string | null;
  /** The percent a resumed upload started from, once. */
  readonly resumedAt: number | null;
};

type Drop = { total: number; ended: number; failed: number; done: number };

type Snapshot = {
  readonly items: readonly UploadItem[];
  /** The live region's text (AC-22). */
  readonly announcement: string;
  /** Uploads that stopped when the page closed: entries kept in `sessionStorage` (AC-17). */
  readonly stopped: number;
  /** Drops whose names were already in the folder: said once per drop (AC-14). */
  readonly notices: readonly string[];
  /** Bumped when a file lands, so the tray refreshes the folder (AC-15). */
  readonly landed: number;
};

/** At most this many files upload at once (AC-15). */
export const maxRunning = 3;
/** A drop of more files than this is refused whole (AC-14). */
export const maxDrop = 1000;
/** A drop of up to this many files announces each end; a larger one a summary (AC-22). */
const announceEach = 10;
const summaryGap = 5000;
/** The waits before asking `HEAD` again while an aborted chunk still holds the lease (AC-16). */
const busyWaits = [1000, 2000, 4000];

let snapshot: Snapshot = {
  items: [],
  announcement: "",
  stopped: 0,
  notices: [],
  landed: 0,
};
let loaded = false;
let nextId = 1;
let nextDrop = 1;
const files = new Map<number, File>();
const controllers = new Map<number, AbortController>();
const urls = new Map<number, string>();
const drops = new Map<number, Drop>();
let lastSummary = 0;
let summaryTimer: number | undefined;
const listeners = new Set<() => void>();

function emit(next: Partial<Snapshot>) {
  snapshot = { ...snapshot, ...next };
  for (const listener of listeners) {
    listener();
  }
}

function update(id: number, change: Partial<UploadItem>) {
  emit({
    items: snapshot.items.map((item) =>
      item.id === id ? { ...item, ...change } : item,
    ),
  });
}

function itemOf(id: number) {
  return snapshot.items.find((item) => item.id === id);
}

function keyOf(item: UploadItem): ResumeKey {
  return {
    project: item.project,
    bucket: item.bucket,
    name: item.name,
    size: item.size,
    last_modified: files.get(item.id)?.lastModified ?? 0,
  };
}

function subscribe(listener: () => void) {
  if (!loaded) {
    loaded = true;
    snapshot = { ...snapshot, stopped: loadEntries().length };
  }
  listeners.add(listener);
  return () => listeners.delete(listener);
}

const serverSnapshot: Snapshot = snapshot;

/** The queue, for components. */
export function useUploads(): Snapshot {
  return useSyncExternalStore(
    subscribe,
    () => snapshot,
    () => serverSnapshot,
  );
}

/** A file to upload and the name it is stored under. */
export type UploadPick = { file: File; name: string };

/**
 * Queues a drop or a pick (AC-14): each file waits its turn; one larger than the bucket's limit fails at once and
 * sends nothing. `existing` are the names already shown in the folder, for the once per drop notice.
 */
export function enqueue(
  target: {
    project: string;
    projectName: string;
    bucket: string;
    folder: string;
    maxFileSize: number;
    existing: ReadonlySet<string>;
  },
  picks: readonly UploadPick[],
) {
  if (picks.length === 0) {
    return;
  }
  const drop = nextDrop++;
  drops.set(drop, { total: picks.length, ended: 0, failed: 0, done: 0 });
  const added: UploadItem[] = [];
  for (const pick of picks) {
    const id = nextId++;
    files.set(id, pick.file);
    const tooLarge = pick.file.size > target.maxFileSize;
    added.push({
      id,
      drop,
      project: target.project,
      projectName: target.projectName,
      bucket: target.bucket,
      folder: target.folder,
      name: pick.name,
      size: pick.file.size,
      tus: pick.file.size > resumableThreshold,
      state: tooLarge ? "failed" : "waiting",
      sent: 0,
      problem: tooLarge
        ? `This file is ${formatBytes(pick.file.size)}, over the bucket's limit of ${formatBytes(target.maxFileSize)}.`
        : null,
      resumedAt: null,
    });
  }
  const repeated = picks.some((p) => target.existing.has(p.name));
  emit({
    items: [...snapshot.items, ...added],
    notices: repeated
      ? [
          ...snapshot.notices,
          `Some names you dropped are already in ${target.bucket}/${target.folder}. Each upload stores a new file beside the one there.`,
        ]
      : snapshot.notices,
  });
  for (const item of added) {
    if (item.state === "failed") {
      ended(item, "failed");
    }
  }
  pump();
}

/** Starts waiting uploads while fewer than three run. */
function pump() {
  let running = snapshot.items.filter((i) => i.state === "uploading").length;
  for (const item of snapshot.items) {
    if (running >= maxRunning) {
      return;
    }
    if (item.state === "waiting") {
      running += 1;
      void run(item.id);
    }
  }
}

/** Why an upload was stopped by the person, read when its request aborts. */
const stopReasons = new Map<number, "paused" | "cancelled">();

function problemOf(error: unknown): string {
  if (error instanceof OrvanoApiError) {
    if (error.status === 401) {
      return "Sign in again, then drop the file to resume.";
    }
    return error.detail;
  }
  if (error instanceof Error && error.message) {
    return error.message;
  }
  return "The upload failed.";
}

/** Waits while `HEAD` answers `423`: the paused chunk still holds the lease (AC-16). Other answers go on. */
async function untilFree(item: UploadItem, url: string, signal: AbortSignal) {
  for (let attempt = 0; ; attempt++) {
    try {
      await tusSend({
        operation: "bucket_upload.head",
        method: "HEAD",
        path: url,
        project: item.project,
        headers: {},
        timeout: 30_000,
        signal,
      });
      return;
    } catch (error) {
      if (!(error instanceof OrvanoApiError && error.status === 423)) {
        return;
      }
      if (attempt >= busyWaits.length) {
        throw new Error(
          "The upload is still busy on the server. Try Resume again in a moment.",
        );
      }
      await new Promise<void>((resolve, reject) => {
        const timer = window.setTimeout(resolve, busyWaits[attempt]);
        signal.addEventListener(
          "abort",
          () => {
            window.clearTimeout(timer);
            reject(signal.reason);
          },
          { once: true },
        );
      });
    }
  }
}

async function run(id: number) {
  const item = itemOf(id);
  const file = files.get(id);
  if (!item || !file) {
    return;
  }
  const controller = new AbortController();
  controllers.set(id, controller);
  stopReasons.delete(id);
  update(id, { state: "uploading", problem: null });

  const key = keyOf(item);
  // An address from a pause or a failure in this tab, else one kept from before a reload.
  const earlier = item.tus ? (urls.get(id) ?? findEntry(key)?.url) : undefined;
  let first = true;
  try {
    if (earlier !== undefined) {
      await untilFree(item, earlier, controller.signal);
    }
    await uploads.upload(
      item.bucket,
      { file, name: item.name },
      {
        project: item.project as `prj_${string}`,
        signal: controller.signal,
        uploadUrl: earlier,
        onUploadCreated: (url) => {
          urls.set(id, url);
          saveEntry(key, url);
        },
        onProgress: ({ sent, total }) => {
          const resumed =
            first && earlier !== undefined && sent > 0 && total > 0;
          first = false;
          update(
            id,
            resumed
              ? { sent, resumedAt: Math.floor((sent / total) * 100) }
              : { sent },
          );
        },
      },
    );
    removeEntry(key);
    urls.delete(id);
    update(id, { state: "done", sent: item.size });
    ended(item, "done");
    emit({ landed: snapshot.landed + 1, stopped: loadEntries().length });
  } catch (error) {
    const reason = stopReasons.get(id);
    if (controller.signal.aborted && reason === "paused") {
      update(id, { state: "paused" });
    } else if (controller.signal.aborted && reason === "cancelled") {
      // Cancel already showed Cancelled.
    } else if (!controller.signal.aborted) {
      if (error instanceof OrvanoApiError && error.status === 404) {
        removeEntry(key);
        urls.delete(id);
      }
      update(id, { state: "failed", problem: problemOf(error) });
      ended(item, "failed");
    }
  } finally {
    controllers.delete(id);
    pump();
  }
}

/** Counts an end for the live region: each one in a small drop, a summary at most every 5 seconds in a large one. */
function ended(item: UploadItem, how: "done" | "failed" | "cancelled") {
  const drop = drops.get(item.drop);
  if (!drop) {
    return;
  }
  drop.ended += 1;
  if (how === "done") {
    drop.done += 1;
  } else if (how === "failed") {
    drop.failed += 1;
  }
  if (drop.total <= announceEach) {
    const word =
      how === "done" ? "uploaded" : how === "failed" ? "failed" : "cancelled";
    emit({ announcement: `${item.name} ${word}.` });
    return;
  }
  const say = () => {
    lastSummary = Date.now();
    summaryTimer = undefined;
    emit({
      announcement: `${drop.done} of ${drop.total} uploaded${drop.failed > 0 ? `, ${drop.failed} failed` : ""}.`,
    });
  };
  if (drop.ended === drop.total) {
    window.clearTimeout(summaryTimer);
    say();
  } else if (summaryTimer === undefined) {
    summaryTimer = window.setTimeout(
      say,
      Math.max(0, summaryGap - (Date.now() - lastSummary)),
    );
  }
}

/** Pause (tus only): aborts the chunk in flight and keeps the address (AC-16). */
export function pause(id: number) {
  const item = itemOf(id);
  if (!item?.tus || item.state !== "uploading") {
    return;
  }
  stopReasons.set(id, "paused");
  controllers.get(id)?.abort();
}

/** Resume or Retry: back in line, continuing from the server's offset for tus (AC-16). */
export function resume(id: number) {
  const item = itemOf(id);
  if (!item || (item.state !== "paused" && item.state !== "failed")) {
    return;
  }
  if (item.problem?.includes("over the bucket's limit")) {
    return;
  }
  const drop = drops.get(item.drop);
  if (drop && item.state === "failed") {
    drop.ended -= 1;
    drop.failed -= 1;
  }
  update(id, { state: "waiting", problem: null, resumedAt: null });
  pump();
}

/** Cancel: aborts, deletes the tus upload on the server (a failed delete is ignored) and forgets it (AC-16). */
export function cancel(id: number) {
  const item = itemOf(id);
  if (!item || item.state === "done" || item.state === "cancelled") {
    return;
  }
  const wasFailed = item.state === "failed";
  stopReasons.set(id, "cancelled");
  controllers.get(id)?.abort();
  const url =
    urls.get(id) ?? (item.tus ? findEntry(keyOf(item))?.url : undefined);
  if (url !== undefined) {
    void tusSend({
      operation: "bucket_upload.cancel",
      method: "DELETE",
      path: url,
      project: item.project,
      headers: {},
      timeout: 30_000,
    }).catch(() => undefined);
  }
  removeEntry(keyOf(item));
  urls.delete(id);
  update(id, { state: "cancelled", problem: null });
  if (!wasFailed) {
    ended(item, "cancelled");
  }
  emit({ stopped: loadEntries().length });
  pump();
}

/** Clear finished: drops Done and Cancelled items from the tray. */
export function clearFinished() {
  const keep = snapshot.items.filter(
    (i) => i.state !== "done" && i.state !== "cancelled",
  );
  for (const item of snapshot.items) {
    if (!keep.includes(item)) {
      files.delete(item.id);
    }
  }
  emit({ items: keep, notices: [] });
}

/** Forgets the "stopped when the page closed" note (the entries stay, so a drop still resumes). */
export function dismissStopped() {
  emit({ stopped: 0 });
}

/** Sign out: abort every upload and empty the queue (AC-15). */
export function abortAll() {
  for (const [id, controller] of controllers) {
    stopReasons.set(id, "cancelled");
    controller.abort();
  }
  controllers.clear();
  files.clear();
  urls.clear();
  drops.clear();
  emit({ items: [], notices: [], announcement: "" });
}

/** Whether anything still runs or waits, for the reload question (AC-15). */
export function isBusy(items: readonly UploadItem[]) {
  return items.some((i) => i.state === "uploading" || i.state === "waiting");
}
