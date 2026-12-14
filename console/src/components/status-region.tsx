import {
  createContext,
  useCallback,
  useContext,
  useEffect,
  useRef,
  useState,
  type ReactNode,
} from "react";

const AnnounceContext = createContext<((text: string) => void) | null>(null);

/**
 * A page's one polite status region (spec 0080, AC-17): the parts of the page say "Copied" or a list's totals through
 * `useAnnounce()`, so the page holds a single live region instead of one per control. Saying the same words again is
 * heard again: the region empties first.
 */
export function StatusRegion({ children }: { children: ReactNode }) {
  const [text, setText] = useState("");
  const timer = useRef<number | undefined>(undefined);
  useEffect(() => () => window.clearTimeout(timer.current), []);
  const announce = useCallback((next: string) => {
    window.clearTimeout(timer.current);
    setText("");
    timer.current = window.setTimeout(() => setText(next), 50);
  }, []);
  return (
    <AnnounceContext.Provider value={announce}>
      {children}
      <p role="status" aria-live="polite" className="sr-only">
        {text}
      </p>
    </AnnounceContext.Provider>
  );
}

/** The page's announcer, or `null` outside a `StatusRegion`. */
export function useAnnounce(): ((text: string) => void) | null {
  return useContext(AnnounceContext);
}
