import { PanelLeft } from "lucide-react";

import { AccountMenu } from "@/auth/account-menu";
import { Button } from "@/components/ui/button";
import {
  Tooltip,
  TooltipContent,
  TooltipTrigger,
} from "@/components/ui/tooltip";
import { Link } from "@/router/navigation";

import { ApprovalsBadge } from "./approvals-badge";
import { InstanceAddress } from "./instance-address";
import { LocalDevBadge } from "./local-dev-badge";
import { sidebarToggleId } from "./nav-drawer";
import type { NavKind } from "./nav-links";
import { ProjectSwitcher } from "./project-switcher";
import { useProjectId } from "./project-id";
import { ThemeMenu } from "./theme-menu";

/** What the top bar needs to draw the sidebar toggle (spec 0074, AC-15). */
export type ToggleState = {
  /** At 1280px and wider the toggle docks or folds the sidebar; below it opens the sheet. */
  wide: boolean;
  expanded: boolean;
  /** The landmark the toggle controls now, or none. */
  controls: string | undefined;
  onToggle: () => void;
};

/**
 * The 48px top bar: the sidebar toggle at the far left (pages with a sidebar only), the placeholder mark and "Orvano",
 * the instance address, the project switcher on project pages (spec 0074, AC-20), the "Local dev" badge with the inbox
 * link on a local dev instance (spec 0059), the "N pending approvals" link inside a project (spec 0061), and the theme
 * and account menus. A later feature adds the command palette trigger (88) on the right.
 */
export function TopBar({
  kind,
  toggle,
}: {
  kind: NavKind | "none";
  toggle: ToggleState | null;
}) {
  return (
    <header className="sticky top-0 z-20 flex h-(--top-bar-height) shrink-0 items-center gap-3 border-b border-border bg-surface px-4">
      {toggle && <SidebarToggle {...toggle} />}
      <Link
        href="/"
        className="flex shrink-0 items-center gap-2 rounded-sm text-ink outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2 focus-visible:ring-offset-background"
      >
        <span aria-hidden="true" className="size-2.5 rounded-sm bg-brand" />
        <span className="text-body font-semibold">Orvano</span>
      </Link>
      {/* Below 640px the project gets the room; the instance address returns on wider screens. */}
      <span className="hidden min-w-0 items-center gap-3 sm:flex">
        <Separator />
        <InstanceAddress />
      </span>
      {kind === "service" && <ProjectCrumb />}
      <div className="ml-auto flex items-center gap-1">
        <LocalDevBadge className="mr-2" />
        {kind === "service" && <ApprovalsBadge />}
        <ThemeMenu />
        <AccountMenu />
      </div>
    </header>
  );
}

function Separator() {
  return (
    <span aria-hidden="true" className="text-border-strong select-none">
      /
    </span>
  );
}

function ProjectCrumb() {
  const project = useProjectId();
  if (project.status !== "valid") {
    return null;
  }
  return (
    <span className="flex min-w-0 items-center gap-1">
      <Separator />
      <ProjectSwitcher id={project.id} />
    </span>
  );
}

/** `⌘B` on macOS, `Ctrl+B` elsewhere (spec 0074, "Shortcut"). */
function shortcutLabel(): string {
  const nav = navigator as Navigator & {
    userAgentData?: { platform?: string };
  };
  const platform = nav.userAgentData?.platform ?? nav.platform;
  return /mac|iphone|ipad/i.test(platform) ? "⌘B" : "Ctrl+B";
}

/** One toggle for the sidebar at every width, named `Sidebar`; focus stays on it after a toggle. */
function SidebarToggle({ wide, expanded, controls, onToggle }: ToggleState) {
  const action = wide
    ? expanded
      ? "Collapse sidebar"
      : "Expand sidebar"
    : "Open sidebar";
  return (
    <Tooltip>
      <TooltipTrigger asChild>
        <Button
          id={sidebarToggleId}
          variant="ghost"
          size="icon-sm"
          aria-label="Sidebar"
          aria-expanded={expanded}
          aria-controls={controls}
          onClick={onToggle}
          className="-ml-1 shrink-0"
        >
          <PanelLeft aria-hidden="true" />
        </Button>
      </TooltipTrigger>
      <TooltipContent side="bottom" sideOffset={6}>
        {action} ({shortcutLabel()})
      </TooltipContent>
    </Tooltip>
  );
}
