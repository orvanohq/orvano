"use client";

import { useEffect, useRef, useState } from "react";

import { cn } from "@/lib/utils";

import { TypeIcon } from "./type-icon";

/** At most this many thumbnails load at once across the page (spec 0052, AC-11: the default `MaxConcurrent`). */
export const maxThumbnailLoads = 2;

/** A link this close to its expiry is fetched again before it starts (AC-11). */
const staleMs = 30_000;

/** How long a failed thumbnail waits before its one more try (AC-11). */
const retryMs = 5_000;

type Ticket = { start: () => void; state: "queued" | "running" | "done" };

let active = 0;
const queue: Ticket[] = [];

function pump() {
  while (active < maxThumbnailLoads && queue.length > 0) {
    const ticket = queue.shift()!;
    ticket.state = "running";
    active += 1;
    ticket.start();
  }
}

/** Waits for a load slot; the answer frees the slot (or leaves the queue) and is safe to call twice. */
export function acquireThumbnailSlot(start: () => void): () => void {
  const ticket: Ticket = { start, state: "queued" };
  queue.push(ticket);
  pump();
  return () => {
    if (ticket.state === "running") {
      active -= 1;
      ticket.state = "done";
      pump();
    } else if (ticket.state === "queued") {
      ticket.state = "done";
      queue.splice(queue.indexOf(ticket), 1);
    }
  };
}

/** How many thumbnails are loading now (for tests through the page). */
export function loadingThumbnails() {
  return active;
}

/**
 * A square thumbnail or the type icon (spec 0052, AC-11). It starts only when its row comes within one screen of the
 * viewport and a slot is free; a failed load is tried once more after 5 seconds, then the icon shows. A link about to
 * expire asks `onStale` for a fresh one first (`false` when it may not refetch again), and shows the icon when none
 * comes. Decorative: the name beside it says what it is.
 */
export function Thumbnail({
  url,
  expiresAt,
  mimeType,
  onStale,
  className,
}: {
  url: string | null;
  expiresAt: string | null;
  mimeType: string;
  onStale: () => boolean;
  className?: string;
}) {
  const box = useRef<HTMLSpanElement>(null);
  const release = useRef<(() => void) | null>(null);
  // Without an observer (never in a supported browser) every thumbnail counts as near the viewport.
  const [visible, setVisible] = useState(
    () => typeof IntersectionObserver === "undefined",
  );
  const [attempt, setAttempt] = useState(0);
  const [src, setSrc] = useState<string | null>(null);
  const [failed, setFailed] = useState(false);
  const [loaded, setLoaded] = useState(false);
  const [shownUrl, setShownUrl] = useState(url);
  // The latest stale callback, so a parent's new function each render does not restart the wait for a slot.
  const stale = useRef(onStale);
  useEffect(() => {
    stale.current = onStale;
  });

  // A fresh link for this entry starts over.
  if (shownUrl !== url) {
    setShownUrl(url);
    setAttempt(0);
    setSrc(null);
    setFailed(false);
    setLoaded(false);
  }

  useEffect(() => {
    const element = box.current;
    if (!element || !url || visible) {
      return;
    }
    const observer = new IntersectionObserver(
      (entries) => {
        if (entries.some((e) => e.isIntersecting)) {
          setVisible(true);
          observer.disconnect();
        }
      },
      { rootMargin: "100% 0px" },
    );
    observer.observe(element);
    return () => observer.disconnect();
  }, [url, visible]);

  useEffect(() => {
    if (!visible || !url || failed || src !== null) {
      return;
    }
    if (expiresAt && Date.parse(expiresAt) - Date.now() < staleMs) {
      if (!stale.current()) {
        setFailed(true);
      }
      return;
    }
    const delay = attempt === 0 ? 0 : retryMs;
    // Until the image starts, leaving gives the place back; once it starts, the slot is the image's until it ends.
    let cancel: (() => void) | null = null;
    const timer = window.setTimeout(() => {
      let started = false;
      const free = acquireThumbnailSlot(() => {
        started = true;
        setSrc(url);
      });
      release.current = free;
      cancel = () => {
        if (!started) {
          free();
        }
      };
    }, delay);
    return () => {
      window.clearTimeout(timer);
      cancel?.();
    };
  }, [visible, url, expiresAt, attempt, failed, src]);

  // A new link, or leaving the page, frees the slot of an image still loading.
  useEffect(
    () => () => {
      release.current?.();
      release.current = null;
    },
    [url],
  );

  const done = () => {
    release.current?.();
    release.current = null;
  };

  return (
    <span
      ref={box}
      className={cn(
        "relative flex shrink-0 items-center justify-center overflow-hidden rounded-sm bg-surface-subtle text-ink-muted",
        className,
      )}
    >
      {!loaded && (
        <TypeIcon kind="file" mimeType={mimeType} className="size-1/2" />
      )}
      {src && !failed && (
        // eslint-disable-next-line @next/next/no-img-element -- a signed link on another origin, not a Next image
        <img
          src={src}
          alt=""
          decoding="async"
          referrerPolicy="no-referrer"
          className={cn(
            "absolute inset-0 size-full object-cover",
            loaded ? "opacity-100" : "opacity-0",
          )}
          onLoad={() => {
            done();
            setLoaded(true);
          }}
          onError={() => {
            done();
            setSrc(null);
            if (attempt === 0) {
              setAttempt(1);
            } else {
              setFailed(true);
            }
          }}
        />
      )}
    </span>
  );
}
