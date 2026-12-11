"use client";

import Link from "next/link";
import { usePathname } from "next/navigation";

import { PageHeader } from "@/components/page-header";
import { cn } from "@/lib/utils";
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
    <div className="mx-auto flex w-full max-w-7xl flex-col gap-6">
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
    </div>
  );
}

/**
 * The Email tab strip: one link per `emailTabs` entry, the current one marked with `aria-current` (`page`, or `true`
 * under a template's editor, which is a page of its own) and an underline.
 */
function EmailTabs({ project }: { project: string }) {
  const path = normalisePath(usePathname());
  return (
    <nav aria-label="Email pages" className="border-b border-border">
      <ul className="-mb-px flex gap-4">
        {emailTabs.map((tab) => {
          // A template's editor sits under the Templates tab.
          const current =
            tab.route === path ||
            (tab.route === emailNav.templates.route &&
              path === emailTemplatePage.route);
          return (
            <li key={tab.route}>
              <Link
                href={projectHref(tab.route, project)}
                aria-current={
                  current ? (tab.route === path ? "page" : "true") : undefined
                }
                className={cn(
                  "inline-flex h-9 items-center border-b-2 px-1 text-body font-medium outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2",
                  current
                    ? "border-brand text-ink"
                    : "border-transparent text-ink-muted hover:text-ink",
                )}
              >
                {tab.label}
              </Link>
            </li>
          );
        })}
      </ul>
    </nav>
  );
}
