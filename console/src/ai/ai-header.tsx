import { PageHeader } from "@/components/page-header";
import { SectionNav } from "@/components/section-nav";
import { usePathname } from "@/router/navigation";
import { aiTabs, normalisePath, serviceNav } from "@/shell/nav";
import { projectHref } from "@/shell/project-id";

/**
 * The AI area's header (spec 0080, AC-8): one `h1` "AI" with the area's description, then the Agents, Activity, Approvals
 * and Setup strip, the current tab marked `page`. Each tab puts its own content under an `h2` below it.
 */
export function AiHeader({ project }: { project: string }) {
  const path = normalisePath(usePathname());
  return (
    <>
      <PageHeader
        title={serviceNav.ai.label}
        description={serviceNav.ai.description}
      />
      <SectionNav
        label="AI pages"
        items={aiTabs.map((tab) => ({
          href: projectHref(tab.route, project),
          label: tab.label,
          current: tab.route === path ? "page" : false,
        }))}
      />
    </>
  );
}
