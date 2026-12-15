import { useEffect, useLayoutEffect, useRef } from "react";
import { ScrollRestoration, useLocation, useNavigate } from "react-router";

import { documentTitle } from "./pages";
import { pageKey, usePage } from "./navigation";

/** How long the focus move waits for the new page's `h1` (spec 0074, AC-6). */
const focusWait = 5000;

/**
 * What Next.js did for every page, in the root layout (spec 0074, "Navigation effects"): the title (AC-4), the route
 * announcer (AC-5), focus on the new page's `h1` (AC-6), the trailing slash (AC-3) and scroll restoration (AC-7).
 * A *page change* is a committed move whose path or `project` parameter differs; the first location is none.
 */
export function PageEffects() {
  const location = useLocation();
  const navigate = useNavigate();
  const page = usePage();
  const region = useRef<HTMLDivElement>(null);
  const lastKey = useRef<string | null>(null);

  useLayoutEffect(() => {
    document.title = documentTitle(page.title);
  }, [page.title, location.key]);

  // A path the router reached without its trailing slash gets it, without a history entry (AC-3).
  useEffect(() => {
    if (!location.pathname.endsWith("/")) {
      void navigate(`${location.pathname}/${location.search}${location.hash}`, {
        replace: true,
        preventScrollReset: true,
        state: location.state,
      });
    }
  }, [location, navigate]);

  const key = pageKey(location.pathname.replace(/\/?$/, "/"), location.search);
  useEffect(() => {
    const previous = lastKey.current;
    lastKey.current = key;
    if (previous === null || previous === key) {
      return;
    }
    // Clear, then write on the next frame, so the same title said twice is still announced.
    const title = page.title;
    if (region.current) {
      region.current.textContent = "";
    }
    const frame = requestAnimationFrame(() => {
      if (region.current) {
        region.current.textContent = title;
      }
    });
    const stopFocus = focusHeading();
    return () => {
      cancelAnimationFrame(frame);
      stopFocus();
    };
    // Only a new page key moves focus; the title comes along with it.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key]);

  return (
    <>
      <div
        ref={region}
        id="route-announcer"
        role="status"
        aria-live="polite"
        aria-atomic="true"
        className="sr-only"
      />
      <ScrollRestoration />
    </>
  );
}

/**
 * Focuses the first `h1` in `main#main` once it renders, waiting up to {@link focusWait}; then `main#main` itself.
 * Stops early when the user moves focus. Answers a function that stops the wait. The command palette calls it for a
 * move that keeps the page key (spec 0088, AC-11).
 */
export function focusHeading(): () => void {
  const startedOn = document.activeElement;
  const moved = () => {
    const active = document.activeElement;
    return active !== null && active !== document.body && active !== startedOn;
  };
  const heading = () => document.querySelector<HTMLElement>("main#main h1");

  const wait: { observer?: MutationObserver; timer?: number } = {};
  const stop = () => {
    wait.observer?.disconnect();
    window.clearTimeout(wait.timer);
  };
  const tryFocus = () => {
    if (moved()) {
      stop();
      return true;
    }
    const target = heading();
    if (target) {
      stop();
      target.focus({ preventScroll: true });
      return true;
    }
    return false;
  };

  if (tryFocus()) {
    return stop;
  }
  wait.observer = new MutationObserver(() => void tryFocus());
  wait.observer.observe(document.body, { childList: true, subtree: true });
  wait.timer = window.setTimeout(() => {
    stop();
    if (!moved()) {
      document
        .querySelector<HTMLElement>("main#main")
        ?.focus({ preventScroll: true });
    }
  }, focusWait);
  return stop;
}
