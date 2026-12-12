"use client";

import Link from "next/link";
import { Suspense } from "react";

import { AccountMenu } from "@/auth/account-menu";
import { useProject } from "@/projects/projects";

import { ApprovalsBadge } from "./approvals-badge";
import { InstanceAddress } from "./instance-address";
import { LocalDevBadge } from "./local-dev-badge";
import { NavDrawer } from "./nav-drawer";
import { useProjectId } from "./project-id";
import { ThemeMenu } from "./theme-menu";
import { useRail } from "./use-rail";

/**
 * The 48px top bar: the menu button (below 768px), the placeholder mark and "Orvano", the instance address,
 * the project's name on project pages (spec 0012), the "Local dev" badge with the inbox link on a local dev instance
 * (spec 0059), the "N pending approvals" link inside a project (spec 0061), and the theme menu. A later feature adds the
 * command palette trigger (88) on the right. The account menu (12) sits after the theme menu.
 */
export function TopBar() {
  const { kind } = useRail();

  return (
    <header className="sticky top-0 z-20 flex h-12 shrink-0 items-center gap-3 border-b border-border bg-surface px-4">
      <NavDrawer />
      <Link
        href="/"
        className="flex items-center gap-2 rounded-sm text-ink outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2 focus-visible:ring-offset-background"
      >
        <span aria-hidden="true" className="size-2.5 rounded-sm bg-brand" />
        <span className="text-body font-semibold">Orvano</span>
      </Link>
      {/* Below 640px the project id gets the room; the instance address returns on wider screens. */}
      <span className="hidden min-w-0 items-center gap-3 sm:flex">
        <Separator />
        <InstanceAddress />
      </span>
      {kind === "service" && (
        <Suspense fallback={null}>
          <ProjectCrumb />
        </Suspense>
      )}
      <div className="ml-auto flex items-center gap-1">
        <LocalDevBadge className="mr-2" />
        {kind === "service" && (
          <Suspense fallback={null}>
            <ApprovalsBadge />
          </Suspense>
        )}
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
  return <ProjectName id={project.id} />;
}

/** The project's name, with its ID as the title text; the ID alone while the name loads (spec 0012). */
function ProjectName({ id }: { id: string }) {
  const project = useProject(id);
  return (
    <>
      <Separator />
      {project.data ? (
        <span title={id} className="truncate text-body font-medium text-ink">
          {project.data.name}
        </span>
      ) : (
        <span className="truncate font-mono text-mono-small text-ink">
          {id}
        </span>
      )}
    </>
  );
}
