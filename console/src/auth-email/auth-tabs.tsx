"use client";

import Link from "next/link";
import { usePathname } from "next/navigation";

import { cn } from "@/lib/utils";
import { authNavItems, normalisePath } from "@/shell/nav";
import { projectHref } from "@/shell/project-id";

/**
 * The Auth area's tab strip (spec 0026, AC-17): one link per `authNav` entry, the current one marked with
 * `aria-current` and an underline, so it never shows by colour alone.
 */
export function AuthTabs({ project }: { project: string }) {
  const path = normalisePath(usePathname());
  return (
    <nav aria-label="Auth pages" className="border-b border-border">
      <ul className="-mb-px flex gap-4">
        {authNavItems.map((item) => {
          const current = item.route === path;
          return (
            <li key={item.route}>
              <Link
                href={projectHref(item.route, project)}
                aria-current={current ? "page" : undefined}
                className={cn(
                  "inline-flex h-9 items-center border-b-2 px-1 text-body font-medium outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2",
                  current
                    ? "border-brand text-ink"
                    : "border-transparent text-ink-muted hover:text-ink",
                )}
              >
                {item.label}
              </Link>
            </li>
          );
        })}
      </ul>
    </nav>
  );
}
