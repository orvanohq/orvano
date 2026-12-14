import { ShieldAlert } from "lucide-react";
import { Link } from "@/router/navigation";

import { useApprovalsCountQuery } from "@/ai/approvals/approvals";

import { pages } from "@/router/pages";

import { projectHref, useProjectId } from "./project-id";

/**
 * The top bar's "N pending approvals" link (spec 0061, AC-19), inside a project only and only when the count is above
 * zero; it opens the AI area's Approvals tab (spec 0080). The count is read again every 30 seconds, on window focus and after each decision. The words carry the
 * meaning; the amber is the mockup's style, never the only signal.
 */
export function ApprovalsBadge() {
  const project = useProjectId();
  if (project.status !== "valid") {
    return null;
  }
  return <ProjectApprovalsBadge project={project.id} />;
}

function ProjectApprovalsBadge({ project }: { project: string }) {
  const count = useApprovalsCountQuery(project);
  const pending = count.data?.pending ?? 0;
  if (pending <= 0) {
    return null;
  }
  return (
    <Link
      href={projectHref(pages.approvals.path, project)}
      className="mr-2 flex shrink-0 items-center gap-1.5 rounded-sm bg-warning-subtle px-2.5 py-1 text-xs font-medium text-ink outline-none hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2 focus-visible:ring-offset-background"
    >
      <ShieldAlert aria-hidden="true" className="size-3.5" strokeWidth={2} />
      {pending === 1 ? "1 pending approval" : `${pending} pending approvals`}
    </Link>
  );
}
