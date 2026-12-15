import { useEffect, useLayoutEffect, useRef, type RefObject } from "react";

import { dropIntent } from "@/palette/intent";

import { ConfirmDialog } from "@/members/confirm-dialog";
import { useBlocker } from "@/router/navigation";

/**
 * Asks before leaving a page with unsaved changes (spec 0056, AC-20; spec 0088, AC-11): the browser's own prompt on a
 * reload or a closed tab, and a dialog when any move inside the console (a link, Back, the project switcher, the
 * command palette) would leave the page. Discard makes the held move; Cancel stays. A move made after the changes
 * were saved or dropped (a delete that resets the form) goes ahead without asking.
 */
export function LeaveGuard({
  dirty,
  description,
  passing,
}: {
  dirty: boolean;
  description: string;
  /** Set by the page right before a move of its own that needs no question (the delete's move to the list). */
  passing?: RefObject<boolean>;
}) {
  const blocker = useBlocker(() => dirty && !passing?.current);
  const opener = useRef<Element | null>(null);
  const leaving = useRef(false);
  const { blocked, proceed } = blocker;

  useEffect(() => {
    if (!dirty) {
      return;
    }
    const ask = (event: BeforeUnloadEvent) => {
      event.preventDefault();
    };
    window.addEventListener("beforeunload", ask);
    return () => window.removeEventListener("beforeunload", ask);
  }, [dirty]);

  // Remember what had focus when a move was held, before the dialog takes it, to give it back on Cancel.
  useLayoutEffect(() => {
    if (blocked) {
      opener.current = document.activeElement;
    }
  }, [blocked]);

  // A move held while the form was resetting (the delete's own move) needs no question.
  useEffect(() => {
    if (blocked && !dirty) {
      proceed();
    }
  }, [blocked, dirty, proceed]);

  return (
    <ConfirmDialog
      open={blocked && dirty}
      onOpenChange={(open) => {
        // After Discard the held move is under way; only a Cancel drops it.
        if (!open && !leaving.current) {
          blocker.reset();
          // A palette action waiting on this move is dropped with it, so it never opens later by surprise.
          dropIntent();
        }
        leaving.current = false;
      }}
      title="Discard unsaved changes?"
      description={description}
      action="Discard changes"
      destructive
      onCloseAutoFocus={(event) => {
        const target = opener.current;
        opener.current = null;
        event.preventDefault();
        if (
          target instanceof HTMLElement &&
          target.isConnected &&
          target !== document.body
        ) {
          target.focus();
        } else {
          document.querySelector<HTMLElement>("main#main h1")?.focus();
        }
      }}
      onConfirm={async () => {
        leaving.current = true;
        blocker.proceed();
      }}
    />
  );
}
