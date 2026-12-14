import * as React from "react";
import { cn } from "@/lib/utils";
import { Slot } from "radix-ui";

import { Separator } from "@/components/ui/separator";
import {
  Tooltip,
  TooltipContent,
  TooltipTrigger,
} from "@/components/ui/tooltip";

/**
 * shadcn's `sidebar` (radix-nova), trimmed for the console (spec 0074, "Sidebar"): the state comes from the shell's own
 * store (`src/shell/sidebar-state.ts`), so there is no `sidebar_state` cookie, no keyboard handler (the shell owns ⌘B
 * with its field rule) and no mobile sheet (the shell's `NavDrawer` serves both the sheet and the drawer). The docked
 * sidebar is sticky under the top bar instead of fixed, and its width animates only while `animating` is set.
 */

type SidebarContextProps = {
  state: "expanded" | "collapsed";
};

const SidebarContext = React.createContext<SidebarContextProps | null>(null);

function useSidebar() {
  const context = React.useContext(SidebarContext);
  if (!context) {
    throw new Error("useSidebar must be used within a SidebarProvider.");
  }
  return context;
}

/** Holds the docked state for the items below and sets the two widths: 240px labelled, 56px as the rail. */
function SidebarProvider({
  open,
  className,
  style,
  children,
  ...props
}: React.ComponentProps<"div"> & { open: boolean }) {
  const value = React.useMemo<SidebarContextProps>(
    () => ({ state: open ? "expanded" : "collapsed" }),
    [open],
  );
  return (
    <SidebarContext.Provider value={value}>
      <div
        data-slot="sidebar-wrapper"
        style={
          {
            "--sidebar-width": "15rem",
            "--sidebar-width-icon": "3.5rem",
            ...style,
          } as React.CSSProperties
        }
        className={cn("group/sidebar-wrapper flex w-full", className)}
        {...props}
      >
        {children}
      </div>
    </SidebarContext.Provider>
  );
}

/** The docked sidebar, from 768px: sticky under the top bar, with its own scroll. */
function Sidebar({
  animating = false,
  className,
  children,
  ...props
}: React.ComponentProps<"div"> & { animating?: boolean }) {
  const { state } = useSidebar();
  return (
    <div
      data-slot="sidebar"
      data-state={state}
      data-collapsible={state === "collapsed" ? "icon" : ""}
      data-animating={animating ? "" : undefined}
      className={cn(
        "group peer sticky top-(--top-bar-height) hidden h-[calc(100svh-var(--top-bar-height))] w-(--sidebar-width) shrink-0 flex-col overflow-hidden border-r border-sidebar-border bg-sidebar text-sidebar-foreground data-animating:transition-[width] data-animating:duration-150 data-animating:ease-out data-[collapsible=icon]:w-(--sidebar-width-icon) md:flex",
        className,
      )}
      {...props}
    >
      {children}
    </div>
  );
}

function SidebarContent({ className, ...props }: React.ComponentProps<"div">) {
  return (
    <div
      data-slot="sidebar-content"
      className={cn(
        "flex min-h-0 flex-1 flex-col gap-0 overflow-x-hidden overflow-y-auto",
        className,
      )}
      {...props}
    />
  );
}

function SidebarFooter({ className, ...props }: React.ComponentProps<"div">) {
  return (
    <div
      data-slot="sidebar-footer"
      className={cn(
        "flex flex-col gap-2 border-t border-sidebar-border p-2",
        className,
      )}
      {...props}
    />
  );
}

function SidebarSeparator({
  className,
  ...props
}: React.ComponentProps<typeof Separator>) {
  return (
    <Separator
      data-slot="sidebar-separator"
      className={cn("mx-2 my-1 w-auto bg-sidebar-border", className)}
      {...props}
    />
  );
}

function SidebarMenu({ className, ...props }: React.ComponentProps<"ul">) {
  return (
    <ul
      data-slot="sidebar-menu"
      className={cn("flex w-full min-w-0 flex-col gap-0.5", className)}
      {...props}
    />
  );
}

function SidebarMenuItem({ className, ...props }: React.ComponentProps<"li">) {
  return (
    <li
      data-slot="sidebar-menu-item"
      className={cn("group/menu-item relative", className)}
      {...props}
    />
  );
}

/**
 * One item: 36px high with its icon and label when expanded, a 40px square with only the icon as the rail. As the rail
 * it shows `tooltip` on hover and focus; expanded it shows none (spec 0074, AC-18).
 */
function SidebarMenuButton({
  asChild = false,
  isActive = false,
  tooltip,
  className,
  ...props
}: React.ComponentProps<"button"> & {
  asChild?: boolean;
  isActive?: boolean;
  tooltip?: string;
}) {
  const Comp = asChild ? Slot.Root : "button";
  const { state } = useSidebar();

  const button = (
    <Comp
      data-slot="sidebar-menu-button"
      data-active={isActive ? "" : undefined}
      className={cn(
        "peer/menu-button flex h-9 w-full items-center gap-3 overflow-hidden rounded-md px-3 text-left text-body text-ink-muted outline-none hover:bg-surface hover:text-ink focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-inset group-data-[collapsible=icon]:size-10 group-data-[collapsible=icon]:justify-center group-data-[collapsible=icon]:px-0 data-active:bg-brand-subtle data-active:font-medium data-active:text-brand-ink data-active:hover:bg-brand-subtle data-active:hover:text-brand-ink [&_svg]:size-5 [&_svg]:shrink-0 [&>span:first-of-type]:truncate",
        className,
      )}
      {...props}
    />
  );

  if (!tooltip || state !== "collapsed") {
    return button;
  }
  return (
    <Tooltip>
      <TooltipTrigger asChild>{button}</TooltipTrigger>
      <TooltipContent side="right" sideOffset={6}>
        {tooltip}
      </TooltipContent>
    </Tooltip>
  );
}

/** A count at the item's right, expanded only. */
function SidebarMenuBadge({
  className,
  ...props
}: React.ComponentProps<"span">) {
  return (
    <span
      data-slot="sidebar-menu-badge"
      className={cn(
        "ml-auto flex h-5 min-w-5 items-center justify-center rounded-sm bg-warning-subtle px-1.5 text-caption font-medium text-ink tabular-nums group-data-[collapsible=icon]:hidden",
        className,
      )}
      {...props}
    />
  );
}

export {
  Sidebar,
  SidebarContent,
  SidebarFooter,
  SidebarMenu,
  SidebarMenuBadge,
  SidebarMenuButton,
  SidebarMenuItem,
  SidebarProvider,
  SidebarSeparator,
  useSidebar,
};
