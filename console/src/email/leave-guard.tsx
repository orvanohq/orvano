"use client";

import { useRouter } from "next/navigation";
import { useEffect, useRef, useState } from "react";

import { ConfirmDialog } from "@/members/confirm-dialog";

/**
 * Asks before leaving a page with unsaved changes (spec 0056, AC-20): the browser's own prompt on a reload or a closed
 * tab, and a dialog when a link inside the console is followed. A link with a modifier key, a new tab or another
 * origin is left alone.
 */
export function LeaveGuard({
  dirty,
  description,
}: {
  dirty: boolean;
  description: string;
}) {
  const router = useRouter();
  const [pending, setPending] = useState<string | null>(null);
  const opener = useRef<HTMLElement | null>(null);

  useEffect(() => {
    if (!dirty) {
      return;
    }
    const ask = (event: BeforeUnloadEvent) => {
      event.preventDefault();
    };
    const click = (event: MouseEvent) => {
      if (
        event.defaultPrevented ||
        event.button !== 0 ||
        event.metaKey ||
        event.ctrlKey ||
        event.shiftKey ||
        event.altKey
      ) {
        return;
      }
      const link =
        event.target instanceof Element
          ? event.target.closest<HTMLAnchorElement>("a[href]")
          : null;
      if (!link || (link.target && link.target !== "_self")) {
        return;
      }
      const url = new URL(link.href, window.location.href);
      if (url.origin !== window.location.origin) {
        return;
      }
      event.preventDefault();
      event.stopPropagation();
      opener.current = link;
      setPending(url.pathname + url.search + url.hash);
    };
    window.addEventListener("beforeunload", ask);
    document.addEventListener("click", click, true);
    return () => {
      window.removeEventListener("beforeunload", ask);
      document.removeEventListener("click", click, true);
    };
  }, [dirty]);

  return (
    <ConfirmDialog
      open={pending !== null}
      onOpenChange={(open) => !open && setPending(null)}
      title="Discard unsaved changes?"
      description={description}
      action="Discard changes"
      destructive
      onCloseAutoFocus={(event) => {
        const target = opener.current;
        opener.current = null;
        if (target?.isConnected) {
          event.preventDefault();
          target.focus();
        }
      }}
      onConfirm={async () => {
        if (pending) {
          // The basePath is part of the link's address; the router adds it again.
          const path = pending.replace(/^\/console(?=\/)/, "");
          router.push(path);
        }
      }}
    />
  );
}
