import {
  createContext,
  useCallback,
  useContext,
  useEffect,
  useMemo,
  useState,
  type ReactNode,
} from "react";

import { themeStorageKey } from "@/shell/theme-script";

export type ThemeChoice = "system" | "light" | "dark";

type ThemeContextValue = {
  theme: ThemeChoice;
  /** The theme on screen: System resolved through the OS. */
  resolvedTheme: "light" | "dark";
  setTheme(theme: string): void;
};

const ThemeContext = createContext<ThemeContextValue | null>(null);

const darkQuery = "(prefers-color-scheme: dark)";

function readChoice(): ThemeChoice {
  try {
    const stored = localStorage.getItem(themeStorageKey);
    return stored === "light" || stored === "dark" ? stored : "system";
  } catch {
    return "system";
  }
}

function resolve(choice: ThemeChoice): "light" | "dark" {
  if (choice !== "system") {
    return choice;
  }
  return matchMedia(darkQuery).matches ? "dark" : "light";
}

/** Sets `data-theme` and `color-scheme` on `<html>`, as the theme script in `index.html` did before the first paint. */
function apply(choice: ThemeChoice): "light" | "dark" {
  const resolved = resolve(choice);
  const root = document.documentElement;
  // No transition while the colours swap (next-themes' disableTransitionOnChange).
  const pause = document.createElement("style");
  pause.textContent = "*,*::before,*::after{transition:none!important}";
  document.head.appendChild(pause);
  root.setAttribute("data-theme", resolved);
  root.style.colorScheme = resolved;
  void window.getComputedStyle(document.body).opacity;
  setTimeout(() => pause.remove(), 1);
  return resolved;
}

/**
 * The console's theme (spec 0074, "Theme"): System by default, kept in `localStorage` under `orvano-theme`, applied
 * to `<html>` as `data-theme` and `color-scheme`. System follows the OS live; a change in another tab follows too.
 */
export function ThemeProvider({ children }: { children: ReactNode }) {
  const [theme, setChoice] = useState<ThemeChoice>(readChoice);
  const [osDark, setOsDark] = useState(() => matchMedia(darkQuery).matches);

  useEffect(() => {
    apply(theme);
    if (theme !== "system") {
      return;
    }
    const media = matchMedia(darkQuery);
    const follow = () => {
      setOsDark(media.matches);
      apply("system");
    };
    media.addEventListener("change", follow);
    return () => media.removeEventListener("change", follow);
  }, [theme]);

  useEffect(() => {
    const onStorage = (event: StorageEvent) => {
      if (event.key === themeStorageKey) {
        setChoice(readChoice());
      }
    };
    window.addEventListener("storage", onStorage);
    return () => window.removeEventListener("storage", onStorage);
  }, []);

  const setTheme = useCallback((next: string) => {
    const choice: ThemeChoice =
      next === "light" || next === "dark" ? next : "system";
    try {
      localStorage.setItem(themeStorageKey, choice);
    } catch {
      // Storage may be off; the choice still holds for this page load.
    }
    setChoice(choice);
  }, []);

  const resolvedTheme: "light" | "dark" =
    theme === "system" ? (osDark ? "dark" : "light") : theme;
  const value = useMemo(
    () => ({ theme, resolvedTheme, setTheme }),
    [theme, resolvedTheme, setTheme],
  );
  return (
    <ThemeContext.Provider value={value}>{children}</ThemeContext.Provider>
  );
}

/** The theme choice and its setter. Outside `ThemeProvider` it reads System and changes nothing. */
export function useTheme(): ThemeContextValue {
  return (
    useContext(ThemeContext) ?? {
      theme: "system",
      resolvedTheme: "light",
      setTheme: () => undefined,
    }
  );
}
