"use client";

// The client half of `<OrvanoProvider>` (spec 0023, AC-12, AC-15): one browser client for the app, and when to ask
// the token route again (after mount, on focus, on navigation).

import {
  createContext,
  createElement,
  useEffect,
  useRef,
  useState,
  type ReactElement,
  type ReactNode,
} from "react";
import { usePathname } from "next/navigation.js";

import {
  createBrowserClient,
  type BrowserClientHandle,
} from "./browser-client.ts";

/** The browser client of the nearest provider. */
export const OrvanoContext = createContext<BrowserClientHandle | null>(null);

const focusAfterMs = 60_000;
const navigationAfterMs = 5_000;

/** The props the Server Component passes down. */
export type OrvanoClientProviderProps = {
  readonly url: string;
  readonly project: string;
  readonly apiPath: string;
  readonly children?: ReactNode;
};

/** Makes the browser client once and keeps its session current. Rendered by `<OrvanoProvider>`. */
export function OrvanoClientProvider(
  props: OrvanoClientProviderProps,
): ReactElement {
  const [handle] = useState(() =>
    createBrowserClient({
      url: props.url,
      project: props.project,
      apiPath: props.apiPath,
    }),
  );
  const pathname = usePathname();
  const mounted = useRef(false);

  // After mount, and on a pathname change when the last answer is over 5 seconds old (a Server Action that signed in
  // or out and redirected).
  useEffect(() => {
    if (!mounted.current) {
      mounted.current = true;
      handle.revalidate();
      return;
    }
    if (Date.now() - handle.lastAnswerAt() > navigationAfterMs) {
      handle.revalidate();
    }
  }, [handle, pathname]);

  useEffect(() => {
    const onFocus = () => {
      if (Date.now() - handle.lastAnswerAt() > focusAfterMs) {
        handle.revalidate();
      }
    };
    window.addEventListener("focus", onFocus);
    return () => {
      window.removeEventListener("focus", onFocus);
    };
  }, [handle]);

  return createElement(
    OrvanoContext.Provider,
    { value: handle },
    props.children,
  );
}
