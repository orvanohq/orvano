/** Says on a page that the signed in role may read it, and who can change things (spec 0098, AC-8). */
export function ReadOnlyNote({ text }: { text: string }) {
  return (
    <p
      role="note"
      className="rounded-md border border-border bg-surface-subtle px-3 py-2 text-small text-ink"
    >
      {text}
    </p>
  );
}
