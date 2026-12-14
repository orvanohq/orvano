import { cn } from "@/lib/utils";

export type ToggleOption<T extends string> = {
  value: T;
  label: string;
  disabled?: boolean;
  /** The ID of a note that says why the option is off. */
  describedBy?: string;
};

/**
 * A single choice between a few modes of one view (spec 0074, AC-25: Logs' Search and Live): a labelled group of
 * buttons with `aria-pressed`, the chosen one raised on `bg-surface`, never the brand fill, which belongs to actions.
 */
export function ToggleGroup<T extends string>({
  label,
  value,
  options,
  onChange,
}: {
  label: string;
  value: T;
  options: ToggleOption<T>[];
  onChange: (value: T) => void;
}) {
  return (
    <div
      role="group"
      aria-label={label}
      className="inline-flex w-fit items-center gap-0.5 rounded-md border border-border bg-surface-subtle p-0.5"
    >
      {options.map((option) => {
        const pressed = option.value === value;
        return (
          <button
            key={option.value}
            type="button"
            aria-pressed={pressed}
            disabled={option.disabled}
            aria-describedby={option.describedBy}
            onClick={() => !pressed && onChange(option.value)}
            className={cn(
              "inline-flex h-7 items-center rounded-sm px-3 text-body font-medium outline-none focus-visible:ring-2 focus-visible:ring-ring disabled:pointer-events-none disabled:opacity-50",
              pressed
                ? "bg-surface text-ink ring-1 ring-border"
                : "text-ink-muted hover:text-ink",
            )}
          >
            {option.label}
          </button>
        );
      })}
    </div>
  );
}
