import { useMemo, type ComponentProps } from "react";
import {
  Link as RouterLink,
  Navigate,
  useLocation,
  useMatches,
  useNavigate,
  useBlocker as useRouterBlocker,
  useSearchParams as useRouterSearchParams,
  type Location,
} from "react-router";

import { notFoundPage, type PageEntry } from "./pages";

/** The path the console is served under; React Router's `basename`. */
export const basePath = "/console";

/**
 * The console's one adapter over React Router (spec 0074, "Files and folders"). It keeps the shapes the pages already
 * use: a path without `/console`, read only search parameters, and `push`, `replace` and `back`. Components import
 * these and this `Link`; nothing outside `src/router/` calls React Router's own hooks.
 */

/** The current path without the `/console` base path, as the address shows it (trailing slash included). */
export function usePathname(): string {
  return useLocation().pathname;
}

/** The current query string as the address writes it (`""` or `?…`), for code that passes it on unchanged. */
export function useSearch(): string {
  return useLocation().search;
}

/** The current query string's parameters. Read only: change the address with `useRouter()`. */
export function useSearchParams(): URLSearchParams {
  return useRouterSearchParams()[0];
}

export type NavigateOptions = {
  /** `false` keeps the scroll position, as Next.js's `{ scroll: false }` did (AC-7). */
  scroll?: boolean;
};

export type ConsoleRouter = {
  push(href: string, options?: NavigateOptions): void;
  replace(href: string, options?: NavigateOptions): void;
  back(): void;
};

/**
 * The key that says whether a move is a *page change* (spec 0074, AC-5): the path plus the `project` parameter. The
 * hash never counts. A move that keeps the key keeps the scroll position and focus.
 */
export function pageKey(pathname: string, search: string): string {
  return `${pathname}?project=${new URLSearchParams(search).get("project") ?? ""}`;
}

/** Whether moving from `location` to `href` (a path inside the console, without `/console`) changes the page. */
function isPageChange(
  location: Pick<Location, "pathname" | "search">,
  href: string,
): boolean {
  const target = new URL(
    href,
    `http://console${location.pathname}${location.search}`,
  );
  return (
    pageKey(target.pathname, target.search) !==
    pageKey(location.pathname, location.search)
  );
}

/** The browser's address without the `/console` base path. */
function currentLocation(): Pick<Location, "pathname" | "search"> {
  const { pathname, search } = window.location;
  return {
    pathname: pathname.startsWith(basePath)
      ? pathname.slice(basePath.length) || "/"
      : pathname,
    search,
  };
}

const addressListeners = new Set<(address: string) => void>();
let lastAddress: string | null = null;

/**
 * Calls `listener` with every new address (path and query without `/console`) the moment the router moves to it, before
 * React renders the page (spec 0088, AC-13). A render can lag behind the address, or be dropped when a second move
 * (Back) overtakes it, so code that must see every move listens here, not in an effect on `usePathname()`.
 */
export function onAddressChange(
  listener: (address: string) => void,
): () => void {
  addressListeners.add(listener);
  return () => addressListeners.delete(listener);
}

/** The router's location changed; called only by `ConsoleRouter`'s subscription. `pathname` carries `/console`. */
export function publishAddress(
  location: Pick<Location, "pathname" | "search">,
) {
  const path = location.pathname.startsWith(basePath)
    ? location.pathname.slice(basePath.length) || "/"
    : location.pathname;
  const address = path + location.search;
  if (address === lastAddress) {
    return;
  }
  lastAddress = address;
  addressListeners.forEach((listener) => listener(address));
}

/** Moves inside the console. `href` is written without `/console`. The object is stable across renders. */
export function useRouter(): ConsoleRouter {
  const navigate = useNavigate();
  return useMemo<ConsoleRouter>(() => {
    // Read the address when the move happens, not when the hook rendered, so the object stays stable.
    const keep = (href: string, options?: NavigateOptions) =>
      options?.scroll === false || !isPageChange(currentLocation(), href);
    return {
      push: (href, options) =>
        void navigate(href, { preventScrollReset: keep(href, options) }),
      replace: (href, options) =>
        void navigate(href, {
          replace: true,
          preventScrollReset: keep(href, options),
        }),
      back: () => void navigate(-1),
    };
  }, [navigate]);
}

export type LinkProps = Omit<ComponentProps<typeof RouterLink>, "to"> & {
  /** A path inside the console without `/console`, as Next.js's `Link` took it. */
  href: string;
  /** `false` keeps the scroll position even on a page change. */
  scroll?: boolean;
};

/** A link inside the console, with Next.js's props (`href`, `scroll`) on React Router's `Link`. */
export function Link({ href, scroll, ...props }: LinkProps) {
  const location = useLocation();
  return (
    <RouterLink
      to={href}
      preventScrollReset={scroll === false || !isPageChange(location, href)}
      {...props}
    />
  );
}

/** Replaces the address with `href` (a path without `/console`) when it renders, with no history entry of its own. */
export function Redirect({ href }: { href: string }) {
  return <Navigate to={href} replace />;
}

/** The page list entry of the page being shown (the deepest route with one), or the not found page. */
export function usePage(): PageEntry {
  const matches = useMatches();
  for (let i = matches.length - 1; i >= 0; i--) {
    const handle = matches[i]?.handle;
    if (isPageEntry(handle)) {
      return handle;
    }
  }
  return notFoundPage;
}

function isPageEntry(value: unknown): value is PageEntry {
  return (
    typeof value === "object" &&
    value !== null &&
    "title" in value &&
    "frame" in value
  );
}

/** A held move (spec 0088, AC-11): `blocked` while a guard asks, then `proceed` makes the move and `reset` drops it. */
export type Blocker = {
  blocked: boolean;
  proceed(): void;
  reset(): void;
};

/**
 * Holds every move inside the console to another path or query while `when` is true (Back, Forward, links, the
 * palette and the project switcher alike), so a guard can ask first. A move that only changes the hash is let through.
 */
export function useBlocker(when: boolean | (() => boolean)): Blocker {
  const blocker = useRouterBlocker(
    ({ currentLocation, nextLocation }) =>
      (typeof when === "function" ? when() : when) &&
      (currentLocation.pathname.replace(/\/?$/, "/") !==
        nextLocation.pathname.replace(/\/?$/, "/") ||
        currentLocation.search !== nextLocation.search),
  );
  return {
    blocked: blocker.state === "blocked",
    proceed: () => blocker.proceed?.(),
    reset: () => blocker.reset?.(),
  };
}
