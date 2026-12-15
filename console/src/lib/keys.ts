/** Whether the browser runs on macOS or iOS, where the shortcut key is ⌘ rather than Ctrl. */
export function isMac(): boolean {
  const nav = navigator as Navigator & {
    userAgentData?: { platform?: string };
  };
  const platform = nav.userAgentData?.platform ?? nav.platform;
  return /mac|iphone|ipad/i.test(platform);
}

/** A shortcut as the platform writes it: `⌘B` on macOS, `Ctrl+B` elsewhere (spec 0074 and spec 0088). */
export function shortcutLabel(key: string): string {
  return isMac() ? `⌘${key}` : `Ctrl+${key}`;
}

/** The `aria-keyshortcuts` value of a ⌘ or Ctrl shortcut on this platform. */
export function ariaShortcut(key: string): string {
  return isMac() ? `Meta+${key}` : `Control+${key}`;
}

/**
 * Whether a key event is the shortcut `key` with ⌘ or Ctrl and no Shift or Alt. With `platform` only this platform's
 * modifier counts (⌘ on macOS, Ctrl elsewhere), so macOS keeps Ctrl+K for the text fields (spec 0088, AC-1);
 * without it either modifier counts, as ⌘B always has (spec 0074).
 */
export function isModKey(
  event: KeyboardEvent,
  key: string,
  { platform = false }: { platform?: boolean } = {},
): boolean {
  if (event.altKey || event.shiftKey) {
    return false;
  }
  const modifier = platform
    ? isMac()
      ? event.metaKey && !event.ctrlKey
      : event.ctrlKey && !event.metaKey
    : event.metaKey || event.ctrlKey;
  return modifier && event.key.toLowerCase() === key.toLowerCase();
}

/** Whether focus sits in a field, an editor, or anything inside an open dialog or sheet. */
export function isTyping(target: EventTarget | null): boolean {
  if (!(target instanceof HTMLElement)) {
    return false;
  }
  return (
    target.isContentEditable ||
    target.closest("input, textarea, select, [contenteditable]") !== null ||
    inDialog(target)
  );
}

/** Whether `target` is inside an open dialog, alert dialog or sheet, other than one marked `data-palette`. */
export function inDialog(target: EventTarget | null): boolean {
  if (!(target instanceof Element)) {
    return false;
  }
  const dialog = target.closest('[role="dialog"], [role="alertdialog"]');
  return dialog !== null && !dialog.hasAttribute("data-palette");
}
