"use client";

import Link from "next/link";
import { usePathname } from "next/navigation";

import { PageHeader } from "@/components/page-header";
import { cn } from "@/lib/utils";
import { emailTabs, normalisePath, serviceNav } from "@/shell/nav";
import { useGuardedProjectId } from "@/shell/project-guard";
import { projectHref } from "@/shell/project-id";

import { ProjectSmtpTab } from "./project-smtp-tab";
import { RecentSends } from "./recent-sends";
import { SendTab } from "./send-tab";
import { TopicsTab } from "./topics-tab";

const item = serviceNav.email;

/**
 * `/console/project/email/` and its tabs (spec 0054, AC-27): the page header, the Send, Topics and SMTP tab strip and
 * the tab. The guard has already loaded the project.
 */
export function EmailPage({ tab }: { tab: "send" | "topics" | "smtp" }) {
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
      ) : tab === "topics" ? (
        <TopicsTab project={project} />
      ) : (
        <ProjectSmtpTab project={project} />
      )}
    </div>
  );
}

/** The Email tab strip: one link per `emailTabs` entry, the current one marked with `aria-current` and an underline. */
function EmailTabs({ project }: { project: string }) {
  const path = normalisePath(usePathname());
  return (
    <nav aria-label="Email pages" className="border-b border-border">
      <ul className="-mb-px flex gap-4">
        {emailTabs.map((tab) => {
          const current = tab.route === path;
          return (
            <li key={tab.route}>
              <Link
                href={projectHref(tab.route, project)}
                aria-current={current ? "page" : undefined}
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
