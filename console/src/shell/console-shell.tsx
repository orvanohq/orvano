import { useEffect, useState, type CSSProperties, type ReactNode } from "react";

import { RoleChangeNotice } from "@/auth/role-change-notice";
import { Sidebar, SidebarProvider } from "@/components/ui/sidebar";
import { breakpoints, useMinWidth } from "@/lib/media";
import { usePage } from "@/router/navigation";

import { NavDrawer, sheetNavId } from "./nav-drawer";
import { SidebarNav, type NavKind } from "./nav-links";
import { PanelSlotContext } from "./secondary-panel";
import { useSidebarState } from "./sidebar-state";
import { TopBar } from "./top-bar";

/** The docked navigation landmark, named by the toggle's `aria-controls` at 1280px and wider. */
const dockedNavId = "console-nav";

/**
 * The console's chrome (spec 0003, "Layout ownership"; spec 0074, AC-14 to AC-22): the top bar, the main sidebar (docked
 * from 768px, in a sheet below 1280px), the secondary panel column of panel pages from 1024px, and `main#main`. The
 * signed in pages and the not found page use it; the entry pages have their own frame (spec 0010).
 */
export function ConsoleShell({ children }: { children: ReactNode }) {
  const page = usePage();
  const kind: NavKind | "none" = page.rail;
  const sidebar = useSidebarState(page.panel ? "panel" : "plain");
  const column = useMinWidth(breakpoints.panel) && page.panel !== undefined;
  const [slot, setSlot] = useState<HTMLDivElement | null>(null);
  const { toggle } = sidebar;
  const hasSidebar = kind !== "none";

  // ⌘B or Ctrl+B toggles the sidebar, except in a field, an editor or an open dialog or sheet (AC-15).
  useEffect(() => {
    if (!hasSidebar) {
      return;
    }
    const onKeyDown = (event: KeyboardEvent) => {
      if (
        !(event.metaKey || event.ctrlKey) ||
        event.altKey ||
        event.shiftKey ||
        event.key.toLowerCase() !== "b" ||
        isTyping(event.target)
      ) {
        return;
      }
      event.preventDefault();
      toggle();
    };
    window.addEventListener("keydown", onKeyDown);
    return () => window.removeEventListener("keydown", onKeyDown);
  }, [hasSidebar, toggle]);

  return (
    <div
      className="flex min-h-svh flex-col"
      style={{ "--top-bar-height": "3rem" } as CSSProperties}
    >
      <TopBar
        kind={kind}
        toggle={
          hasSidebar
            ? {
                wide: sidebar.wide,
                expanded: sidebar.wide
                  ? sidebar.docked === "expanded"
                  : sidebar.sheetOpen,
                controls: sidebar.wide
                  ? dockedNavId
                  : sidebar.sheetOpen
                    ? sheetNavId
                    : undefined,
                onToggle: toggle,
              }
            : null
        }
      />
      <SidebarProvider open={sidebar.docked === "expanded"} className="flex-1">
        {hasSidebar && (
          <>
            <Sidebar animating={sidebar.animating}>
              <SidebarNav kind={kind} id={dockedNavId} />
            </Sidebar>
            <NavDrawer kind={kind} open={sidebar.sheetOpen} />
          </>
        )}
        {column && (
          // The panel's column: an empty box of its width until the area portals its panel in, so nothing shifts.
          <div
            ref={setSlot}
            className="sticky top-(--top-bar-height) flex h-[calc(100svh-var(--top-bar-height))] w-56 shrink-0 flex-col overflow-y-auto border-r border-border bg-surface-subtle"
          />
        )}
        <PanelSlotContext.Provider value={column ? slot : null}>
          <main
            id="main"
            tabIndex={-1}
            className="min-w-0 flex-1 p-6 outline-none"
          >
            <RoleChangeNotice />
            {children}
          </main>
        </PanelSlotContext.Provider>
      </SidebarProvider>
    </div>
  );
}

/** Where ⌘B belongs to what has focus: a field, an editor, or anything inside an open dialog or sheet. */
function isTyping(target: EventTarget | null): boolean {
  if (!(target instanceof HTMLElement)) {
    return false;
  }
  return (
    target.isContentEditable ||
    target.closest("input, textarea, select, [contenteditable]") !== null ||
    target.closest('[role="dialog"], [role="alertdialog"]') !== null
  );
}
