import { useSyncExternalStore } from "react";

/**
 * The palette's open state and its one announcer (spec 0088, AC-3, AC-12, AC-13), shared by the trigger, the ⌘K
 * handler, the dialog and the components that run an action after it closed.
 */
let open = false;
let message = { text: "", id: 0 };
let trigger: HTMLElement | null = null;
const listeners = new Set<() => void>();
const notify = () => listeners.forEach((listener) => listener());

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

/** What had focus when the palette opened, to give it back on a close with no choice (AC-3). */
let returnTo: Element | null = null;

export function setPaletteOpen(next: boolean) {
  if (open !== next) {
    if (next) {
      returnTo = document.activeElement;
    }
    open = next;
    notify();
  }
}

/** Gives focus back to what had it when the palette opened, or to the trigger when that is gone. */
export function restorePaletteFocus() {
  const target =
    returnTo instanceof HTMLElement &&
    returnTo.isConnected &&
    returnTo !== document.body
      ? returnTo
      : trigger;
  returnTo = null;
  target?.focus();
}

export function togglePalette() {
  setPaletteOpen(!open);
}

export function usePaletteOpen(): boolean {
  return useSyncExternalStore(subscribe, () => open);
}

/** Says `text` in the palette's polite region outside the dialog, so it is heard after the dialog closed. */
export function announce(text: string) {
  message = { text, id: message.id + 1 };
  notify();
}

export function useAnnouncement(): { text: string; id: number } {
  return useSyncExternalStore(subscribe, () => message);
}

/** The top bar trigger registers its button, so a dialog the palette opens can give focus back to it. */
export function setPaletteTrigger(element: HTMLElement | null) {
  trigger = element;
}

export function paletteTrigger(): HTMLElement | null {
  return trigger;
}

/** The second step's way back to the first, for Escape (spec 0088, AC-14); it answers false in the first step. */
let back: (() => boolean) | null = null;

export function setPaletteBack(handler: (() => boolean) | null) {
  back = handler;
}

/** Goes back a step; false when the palette is in its first step (Escape then closes it). */
export function paletteBack(): boolean {
  return back?.() ?? false;
}

/**
 * Whether the choice being made asked for a new tab: ⌘ or Ctrl held on the last Enter or pointer press (AC-11). cmdk's
 * `onSelect` carries no event, so the palette notes the modifiers just before it fires.
 */
let newTab = false;

export function noteNewTab(wanted: boolean) {
  newTab = wanted;
}

/** Reads and clears the new tab wish of the choice being made. */
export function takeNewTab(): boolean {
  const wanted = newTab;
  newTab = false;
  return wanted;
}

/** A same page move the palette made, waiting for its address to commit (AC-11): its href and the title to say. */
let arrival: { href: string; title: string } | null = null;

/** Records a same page move; {@link takeArrival} finishes it when the address shows it. */
export function expectArrival(href: string, title: string) {
  arrival = { href, title };
}

/**
 * Called on every committed address: the title to announce when it is the awaited same page move, else null. Any
 * other address drops the wait.
 */
export function takeArrival(
  address: string,
  same: (address: string, href: string) => boolean,
): string | null {
  const waiting = arrival;
  arrival = null;
  return waiting && same(address, waiting.href) ? waiting.title : null;
}
