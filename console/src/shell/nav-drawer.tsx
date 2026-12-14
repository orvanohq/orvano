import { useEffect, useRef } from "react";

import {
  Sheet,
  SheetContent,
  SheetDescription,
  SheetHeader,
  SheetTitle,
} from "@/components/ui/sheet";
import { SidebarProvider } from "@/components/ui/sidebar";
import { pageKey, usePathname, useSearch } from "@/router/navigation";

import { SidebarNav, type NavKind } from "./nav-links";
import { setSheetOpen } from "./sidebar-state";

/** The sheet's navigation landmark, named by the toggle's `aria-controls` while it is open. */
export const sheetNavId = "console-nav-sheet";

/**
 * The labelled list as a 240px sheet from the left (spec 0074, "Sidebar"): the sidebar toggle opens it from 768 to
 * 1279px, where the docked sidebar is the rail, and below 768px, where it is the only navigation. It is modal, so the
 * docked navigation of the same name is hidden from assistive technology while it is open, and it is unmounted closed.
 */
/** The top bar's sidebar toggle, which opens the sheet and takes focus back when it closes. */
export const sidebarToggleId = "sidebar-toggle";

export function NavDrawer({ kind, open }: { kind: NavKind; open: boolean }) {
  const chose = useRef(false);
  const location = pageKey(usePathname(), useSearch());

  // Any move closes it, Back and Forward included.
  useEffect(() => {
    setSheetOpen(false);
  }, [location]);

  return (
    <Sheet
      open={open}
      onOpenChange={(next) => {
        chose.current = false;
        setSheetOpen(next);
      }}
    >
      <SheetContent
        side="left"
        className="gap-0 bg-sidebar p-0"
        onCloseAutoFocus={(event) => {
          // After a link the page effects move focus to the new page's heading. Otherwise focus goes back to the
          // sidebar toggle that opened it: the sheet has no SheetTrigger, so Radix would leave it on the body.
          event.preventDefault();
          if (chose.current) {
            chose.current = false;
            return;
          }
          document.getElementById(sidebarToggleId)?.focus();
        }}
      >
        <SheetHeader className="border-b border-border px-4 py-3">
          <SheetTitle>Navigation</SheetTitle>
          <SheetDescription className="sr-only">
            {kind === "service"
              ? "Go to a page in this project"
              : "Go to a page in this instance"}
          </SheetDescription>
        </SheetHeader>
        <SidebarProvider open className="min-h-0 flex-1 flex-col">
          <SidebarNav
            kind={kind}
            id={sheetNavId}
            onSelect={() => {
              chose.current = true;
              setSheetOpen(false);
            }}
          />
        </SidebarProvider>
      </SheetContent>
    </Sheet>
  );
}
