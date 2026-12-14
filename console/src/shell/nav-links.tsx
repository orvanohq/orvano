import { Fragment } from "react";

import { useApprovalsCountQuery } from "@/ai/approvals/approvals";
import { hasRole, useRole } from "@/auth/roles";
import {
  SidebarContent,
  SidebarFooter,
  SidebarMenu,
  SidebarMenuBadge,
  SidebarMenuButton,
  SidebarMenuItem,
  SidebarSeparator,
  useSidebar,
} from "@/components/ui/sidebar";
import { Link, usePathname } from "@/router/navigation";

import {
  instanceNavFooter,
  instanceNavGroups,
  isCurrent,
  isListed,
  serviceNav,
  serviceNavFooter,
  serviceNavGroups,
  type NavItem,
} from "./nav";
import { projectHref, useProjectId } from "./project-id";

export type NavKind = "instance" | "service";

/**
 * The main navigation's list (spec 0074, AC-18), the same in the docked sidebar and in the sheet: the groups with a
 * separator between them, then the bottom item. Items above the signed in role and, in a release build, placeholder
 * pages are left out. On project pages every link carries `?project=`.
 */
export function SidebarNav({
  kind,
  id,
  onSelect,
}: {
  kind: NavKind;
  /** The landmark's id, for the toggle's `aria-controls`. */
  id: string;
  /** Called when a link is chosen (the sheet closes). */
  onSelect?: () => void;
}) {
  const pathname = usePathname();
  const role = useRole();
  const project = useProjectId();
  const projectId =
    kind === "service" && project.status === "valid" ? project.id : null;
  const shows = (item: NavItem) =>
    isListed(item) && (!item.minRole || hasRole(role, item.minRole));
  const groups = (kind === "service" ? serviceNavGroups : instanceNavGroups)
    .map((group) => group.filter(shows))
    .filter((group) => group.length > 0);
  const footer = kind === "service" ? serviceNavFooter : instanceNavFooter;

  const entry = (item: NavItem) => (
    <NavEntry
      key={item.route}
      item={item}
      href={projectId ? projectHref(item.route, projectId) : item.route}
      current={isCurrent(item, pathname)}
      project={projectId}
      onSelect={onSelect}
    />
  );

  return (
    <nav
      id={id}
      aria-label={kind === "service" ? "Project" : "Instance"}
      className="flex min-h-0 flex-1 flex-col"
    >
      <SidebarContent className="p-2">
        {groups.map((group, index) => (
          <Fragment key={group[0]?.route}>
            {index > 0 && <SidebarSeparator />}
            <SidebarMenu>{group.map(entry)}</SidebarMenu>
          </Fragment>
        ))}
      </SidebarContent>
      {shows(footer) && (
        <SidebarFooter>
          <SidebarMenu>{entry(footer)}</SidebarMenu>
        </SidebarFooter>
      )}
    </nav>
  );
}

function NavEntry({
  item,
  href,
  current,
  project,
  onSelect,
}: {
  item: NavItem;
  href: string;
  current: boolean;
  project: string | null;
  onSelect?: () => void;
}) {
  const { state } = useSidebar();
  const collapsed = state === "collapsed";
  const Icon = item.icon;
  return (
    <SidebarMenuItem>
      <SidebarMenuButton asChild isActive={current} tooltip={item.label}>
        <Link
          href={href}
          onClick={onSelect}
          aria-current={current ? "page" : undefined}
          aria-label={collapsed ? item.label : undefined}
        >
          <Icon aria-hidden="true" strokeWidth={1.5} />
          <span className="group-data-[collapsible=icon]:hidden">
            {item.label}
          </span>
          {item === serviceNav.ai && project && !collapsed && (
            <PendingBadge project={project} />
          )}
        </Link>
      </SidebarMenuButton>
    </SidebarMenuItem>
  );
}

/** The Approvals item's count, from the query the top bar badge reads; its name says it in words. */
function PendingBadge({ project }: { project: string }) {
  const pending = useApprovalsCountQuery(project).data?.pending ?? 0;
  if (pending <= 0) {
    return null;
  }
  const words =
    pending === 1 ? "1 pending approval" : `${pending} pending approvals`;
  return (
    <>
      <span className="sr-only">, {words}</span>
      <SidebarMenuBadge aria-hidden="true">{pending}</SidebarMenuBadge>
    </>
  );
}
