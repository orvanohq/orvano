import { Search } from "lucide-react";
import { useCallback } from "react";

import { Button } from "@/components/ui/button";
import {
  Tooltip,
  TooltipContent,
  TooltipTrigger,
} from "@/components/ui/tooltip";
import { ariaShortcut, shortcutLabel } from "@/lib/keys";

import { setPaletteOpen, setPaletteTrigger } from "./store";

/**
 * The top bar's palette button (spec 0088, AC-2): 220px with "Search or run…" and the shortcut from 1024px wide, a
 * 32px icon button below. Either way it is named "Search or run a command" and opens the palette.
 */
export function PaletteTrigger() {
  const ref = useCallback((element: HTMLButtonElement | null) => {
    setPaletteTrigger(element);
  }, []);
  const shortcut = shortcutLabel("K");
  return (
    <Tooltip>
      <TooltipTrigger asChild>
        <Button
          ref={ref}
          variant="secondary"
          size="sm"
          aria-keyshortcuts={ariaShortcut("K")}
          aria-haspopup="dialog"
          onClick={() => setPaletteOpen(true)}
          className="size-8 justify-center px-0 lg:w-55 lg:justify-start lg:gap-2 lg:px-2.5"
        >
          <Search aria-hidden="true" className="text-ink-muted" />
          {/* The name is the visible words plus the hidden rest, so it starts with what a voice user reads (WCAG 2.5.3). */}
          <span className="sr-only lg:not-sr-only lg:flex-1 lg:text-left lg:font-normal lg:text-ink-muted">
            Search or run<span className="sr-only"> a command</span>
            <span aria-hidden="true">…</span>
          </span>
          <kbd
            aria-hidden="true"
            className="hidden rounded-sm border border-border px-1.5 font-sans text-caption text-ink-muted lg:inline"
          >
            {shortcut}
          </kbd>
        </Button>
      </TooltipTrigger>
      <TooltipContent side="bottom" sideOffset={6}>
        Search or run ({shortcut})
      </TooltipContent>
    </Tooltip>
  );
}
