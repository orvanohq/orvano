import { usePathname } from "@/router/navigation";

import { PageHeader } from "@/components/page-header";
import {
  emailNav,
  emailTabs,
  emailTemplatePage,
  normalisePath,
  serviceNav,
} from "@/shell/nav";
import { useGuardedProjectId } from "@/shell/project-guard";
import { projectHref } from "@/shell/project-id";

import { LogTab } from "./log-tab";
import { ProjectSmtpTab } from "./project-smtp-tab";
import { RecentSends } from "./recent-sends";
import { SendTab } from "./send-tab";
import { TemplateEditor } from "./template-editor";
import { TemplatesTab } from "./templates-tab";
import { TopicsTab } from "./topics-tab";
import { Page } from "@/components/page";
import { SectionNav } from "@/components/section-nav";

const item = serviceNav.email;

/** Which part of the Email page a route shows. */
export type EmailTab =
  "send" | "templates" | "template" | "topics" | "log" | "smtp";

/**
 * `/console/project/email/` and its tabs (spec 0054, AC-27; spec 0056, AC-20): the page header, the Send, Templates,
 * Topics, Log and SMTP tab strip and the tab, or a template's editor. The guard has already loaded the project.
 */
export function EmailPage({ tab }: { tab: EmailTab }) {
  const project = useGuardedProjectId();
  return (
    <Page width="form">
      <PageHeader title={item.title} description={item.description} />
      <EmailTabs project={project} />
      {tab === "send" ? (
        <>
          <SendTab project={project} />
          <RecentSends project={project} />
        </>
      ) : tab === "templates" ? (
        <TemplatesTab project={project} />
      ) : tab === "template" ? (
        <TemplateEditor project={project} />
      ) : tab === "topics" ? (
        <TopicsTab project={project} />
      ) : tab === "log" ? (
        <LogTab project={project} />
      ) : (
        <ProjectSmtpTab project={project} />
      )}
    </Page>
  );
}

/**
 * The Email tab strip (spec 0074, AC-25): `SectionNav` over `emailTabs`, the current one marked `page`, or `true` under
 * a template's editor, which is a page of its own.
 */
function EmailTabs({ project }: { project: string }) {
  const path = normalisePath(usePathname());
  return (
    <SectionNav
      label="Email pages"
      items={emailTabs.map((tab) => ({
        href: projectHref(tab.route, project),
        label: tab.label,
        // A template's editor sits under the Templates tab.
        current:
          tab.route === path
            ? "page"
            : tab.route === emailNav.templates.route &&
                path === emailTemplatePage.route
              ? "true"
              : false,
      }))}
    />
  );
}
