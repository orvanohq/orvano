import { Copy } from "lucide-react";
import { useRef } from "react";

import { Button } from "@/components/ui/button";

/** What a copy did, for the page's one polite status region to say. */
export type CopyOutcome = "copied" | "selected";

/** The words the page's status region says for a copy's outcome. */
export const copyOutcomeText: Record<CopyOutcome, string> = {
  copied: "Copied",
  selected: "Press Ctrl+C or ⌘C to copy",
};

/**
 * A read only block of text to copy (spec 0080, AC-11, AC-15): a `pre` that takes focus (`tabIndex={0}`) and is named
 * by `label`, so a keyboard user can reach it and select its text, with an optional file name above it and a Copy
 * button named after what it copies. When the clipboard refuses, the block's text is selected instead. The outcome
 * goes to `onCopied`, which says it in the page's one status region: the block has none of its own.
 */
export function CopyBlock({
  text,
  label,
  file,
  onCopied,
}: {
  text: string;
  /** The block's accessible name, such as "Setup command" or "Cursor configuration". */
  label: string;
  /** The file the text goes in, when it is a file and not a command. */
  file?: string;
  onCopied: (outcome: CopyOutcome) => void;
}) {
  const block = useRef<HTMLPreElement>(null);

  const copy = async () => {
    try {
      await navigator.clipboard.writeText(text);
      onCopied("copied");
    } catch {
      const element = block.current;
      const selection = window.getSelection();
      if (element && selection) {
        const range = document.createRange();
        range.selectNodeContents(element);
        selection.removeAllRanges();
        selection.addRange(range);
        element.focus();
      }
      onCopied("selected");
    }
  };

  return (
    <div className="flex flex-col rounded-md border border-border bg-surface-subtle">
      <div className="flex min-h-9 items-center justify-between gap-2 border-b border-border pr-1 pl-3">
        <span className="truncate font-mono text-mono-small text-ink-muted">
          {file ?? "Terminal"}
        </span>
        <Button
          type="button"
          variant="ghost"
          size="sm"
          onClick={() => void copy()}
          aria-label={`Copy ${label.toLowerCase()}`}
          className="text-ink-muted hover:text-ink"
        >
          <Copy aria-hidden="true" data-icon="inline-start" />
          Copy
        </Button>
      </div>
      <pre
        ref={block}
        tabIndex={0}
        role="region"
        aria-label={label}
        className="overflow-x-auto rounded-b-md p-3 font-mono text-mono text-ink outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-inset"
      >
        <code>{text}</code>
      </pre>
    </div>
  );
}
