import { ChevronsUpDown } from "lucide-react";
import { createContext, useContext, useState, type ReactNode } from "react";
import { createPortal } from "react-dom";

import { Button } from "@/components/ui/button";
import {
  Sheet,
  SheetContent,
  SheetDescription,
  SheetHeader,
  SheetTitle,
  SheetTrigger,
} from "@/components/ui/sheet";
import { breakpoints, useMinWidth } from "@/lib/media";
import { usePathname, useSearch } from "@/router/navigation";

/** The shell's panel column, from 1024px on panel pages; `null` elsewhere or before it mounts. */
export const PanelSlotContext = createContext<HTMLElement | null>(null);

/**
 * An area's secondary panel (spec 0074, AC-21 and AC-22). From 1024px it renders in the shell's column between the
 * sidebar and `main`, through a portal, so it keeps the area's context (the migration flow, the guarded project) while
 * it sits outside `main`. Below 1024px a picker button at the top of `main` opens the same panel in a left sheet.
 * The area frame renders inside the project guard, so the panel mounts only once the project has loaded.
 */
export function SecondaryPanel({
  noun,
  plural,
  current,
  children,
}: {
  /** One item, for the picker: `Table`. */
  noun: string;
  /** The panel's name and the picker's text when nothing is chosen: `Tables`. */
  plural: string;
  /** The chosen item from the address, or `null`. */
  current: string | null;
  /** The panel: a `nav` named `plural`. */
  children: ReactNode;
}) {
  const column = useMinWidth(breakpoints.panel);
  const slot = useContext(PanelSlotContext);
  if (column) {
    return slot ? createPortal(children, slot) : null;
  }
  return (
    <PanelPicker
      label={current ? `${noun}: ${current}` : plural}
      title={plural}
    >
      {children}
    </PanelPicker>
  );
}

function PanelPicker({
  label,
  title,
  children,
}: {
  label: string;
  title: string;
  children: ReactNode;
}) {
  const [open, setOpen] = useState(false);
  // The whole address, `?table=` included: choosing an item moves it, which closes the sheet, and Radix returns focus
  // to the button.
  const address = `${usePathname()}${useSearch()}`;
  const [shown, setShown] = useState(address);
  if (shown !== address) {
    setShown(address);
    setOpen(false);
  }

  return (
    <Sheet open={open} onOpenChange={setOpen}>
      <SheetTrigger asChild>
        <Button variant="secondary" className="max-w-full self-start">
          <span className="truncate">{label}</span>
          <ChevronsUpDown aria-hidden="true" className="text-ink-muted" />
        </Button>
      </SheetTrigger>
      <SheetContent side="left" className="gap-0 bg-surface-subtle p-0">
        <SheetHeader className="border-b border-border px-4 py-3">
          <SheetTitle>{title}</SheetTitle>
          <SheetDescription className="sr-only">
            Choose one to open it.
          </SheetDescription>
        </SheetHeader>
        <div className="min-h-0 flex-1 overflow-y-auto">{children}</div>
      </SheetContent>
    </Sheet>
  );
}
