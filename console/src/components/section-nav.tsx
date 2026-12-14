import { ChevronDown } from "lucide-react";
import {
  useCallback,
  useEffect,
  useLayoutEffect,
  useRef,
  useState,
} from "react";

import { Button } from "@/components/ui/button";
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuTrigger,
} from "@/components/ui/dropdown-menu";
import { breakpoints, useMinWidth } from "@/lib/media";
import { cn } from "@/lib/utils";
import { Link } from "@/router/navigation";

export type SectionNavItem = {
  href: string;
  label: string;
  /** `page` for the page itself, `true` for a page that sits under this tab (a template's editor under Templates). */
  current: "page" | "true" | false;
};

/**
 * The one tab strip between the pages of an area (spec 0074, AC-25): the Auth, table, bucket, function and Email
 * tabs. Links with `aria-current` and a 2px brand underline (never colour alone), a horizontal scroll that keeps the
 * current tab in view, and an inset focus ring the scroll never clips. Where the tabs overflow a fade marks the
 * hidden edge; below 640px a More menu also lists the tabs that are not fully in view. Radix `Tabs` stay only for
 * views inside one page.
 */
export function SectionNav({
  label,
  items,
}: {
  label: string;
  items: SectionNavItem[];
}) {
  const strip = useRef<HTMLUListElement>(null);
  const narrow = !useMinWidth(breakpoints.small);
  const [edges, setEdges] = useState({ start: false, end: false });
  const [hidden, setHidden] = useState<string[]>([]);

  const measure = useCallback(() => {
    const node = strip.current;
    if (!node) {
      return;
    }
    const left = node.scrollLeft;
    const right = left + node.clientWidth;
    setEdges({ start: left > 1, end: right < node.scrollWidth - 1 });
    const out: string[] = [];
    for (const link of node.querySelectorAll<HTMLElement>("[data-tab]")) {
      const start = link.offsetLeft;
      if (start < left - 1 || start + link.offsetWidth > right + 1) {
        out.push(link.dataset.tab ?? "");
      }
    }
    setHidden((was) =>
      was.length === out.length && was.every((href, i) => href === out[i])
        ? was
        : out,
    );
  }, []);

  // The current tab scrolls into view when it changes and when the strip's width does (the More button taking its
  // place narrows it), moving only the strip, never the page.
  const reveal = useCallback(() => {
    const node = strip.current;
    const link = node?.querySelector<HTMLElement>("[aria-current]");
    if (node && link) {
      const start = link.offsetLeft;
      const end = start + link.offsetWidth;
      if (start < node.scrollLeft) {
        node.scrollLeft = start;
      } else if (end > node.scrollLeft + node.clientWidth) {
        node.scrollLeft = end - node.clientWidth;
      }
    }
    measure();
  }, [measure]);

  const current = items.find((item) => item.current)?.href;
  useLayoutEffect(reveal, [current, reveal]);

  useEffect(() => {
    const node = strip.current;
    if (!node) {
      return;
    }
    const observer = new ResizeObserver(reveal);
    observer.observe(node);
    return () => observer.disconnect();
  }, [reveal]);

  const more = narrow ? items.filter((item) => hidden.includes(item.href)) : [];

  return (
    <nav aria-label={label} className="flex items-end border-b border-border">
      <div className="relative min-w-0 flex-1">
        <ul
          ref={strip}
          onScroll={measure}
          className="-mb-px flex gap-4 overflow-x-auto [scrollbar-width:none] [&::-webkit-scrollbar]:hidden"
        >
          {items.map((item) => (
            <li key={item.href} className="shrink-0">
              <Link
                href={item.href}
                data-tab={item.href}
                aria-current={item.current || undefined}
                className={cn(
                  "inline-flex h-9 items-center rounded-t-sm border-b-2 px-1 text-body font-medium whitespace-nowrap outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-inset",
                  item.current
                    ? "border-brand text-ink"
                    : "border-transparent text-ink-muted hover:text-ink",
                )}
              >
                {item.label}
              </Link>
            </li>
          ))}
        </ul>
        {edges.start && (
          <span
            aria-hidden="true"
            className="pointer-events-none absolute inset-y-0 left-0 w-6 bg-linear-to-r from-background to-transparent"
          />
        )}
        {edges.end && (
          <span
            aria-hidden="true"
            className="pointer-events-none absolute inset-y-0 right-0 w-6 bg-linear-to-l from-background to-transparent"
          />
        )}
      </div>
      {more.length > 0 && (
        <DropdownMenu modal={false}>
          <DropdownMenuTrigger asChild>
            <Button variant="ghost" size="sm" className="mb-0.5 shrink-0">
              More
              <ChevronDown aria-hidden="true" />
            </Button>
          </DropdownMenuTrigger>
          <DropdownMenuContent align="end">
            {more.map((item) => (
              <DropdownMenuItem key={item.href} asChild>
                <Link
                  href={item.href}
                  aria-current={item.current || undefined}
                  className={cn(item.current && "font-medium text-brand-ink")}
                >
                  {item.label}
                </Link>
              </DropdownMenuItem>
            ))}
          </DropdownMenuContent>
        </DropdownMenu>
      )}
    </nav>
  );
}
