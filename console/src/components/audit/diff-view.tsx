import { useId } from "react";
import type { AuditDiff } from "@orvano/management";

/** A value as the table shows it: a string as text, anything else as compact JSON. */
function show(value: unknown): string {
  return typeof value === "string" ? value : JSON.stringify(value);
}

function Missing() {
  return (
    <>
      <span aria-hidden="true">—</span>
      <span className="sr-only">not set</span>
    </>
  );
}

/** A side of a diff as its fields: an object, or `null` when that side is empty. */
function fieldsOf(value: unknown): Record<string, unknown> | null {
  return typeof value === "object" && value !== null && !Array.isArray(value)
    ? (value as Record<string, unknown>)
    : null;
}

/**
 * The changed fields of an audit row (spec 0014, AC-18; shared by the Audit log and the AI area's Activity since spec
 * 0080): Field, Before and After, or the created or removed fields alone.
 */
export function DiffView({ diff }: { diff: AuditDiff | null }) {
  const headingId = useId();
  if (!diff || (!fieldsOf(diff.before) && !fieldsOf(diff.after))) {
    return (
      <section className="flex flex-col gap-2">
        <h3 className="text-h3 text-ink">Changes</h3>
        <p className="text-body text-ink-muted">
          No field changes were recorded for this event.
        </p>
      </section>
    );
  }

  const before = fieldsOf(diff.before);
  const after = fieldsOf(diff.after);
  const heading = !before ? "Created with" : !after ? "Removed" : "Changes";
  const fields = [
    ...new Set([...Object.keys(before ?? {}), ...Object.keys(after ?? {})]),
  ];
  return (
    <section aria-labelledby={headingId} className="flex flex-col gap-2">
      <h3 id={headingId} className="text-h3 text-ink">
        {heading}
      </h3>
      <div className="overflow-x-auto rounded-md border border-border">
        <table className="w-full text-sm">
          <thead className="bg-surface-subtle text-left text-ink-muted">
            <tr>
              <th scope="col" className="px-3 py-2 font-medium">
                Field
              </th>
              {before && (
                <th scope="col" className="px-3 py-2 font-medium">
                  Before
                </th>
              )}
              {after && (
                <th scope="col" className="px-3 py-2 font-medium">
                  After
                </th>
              )}
            </tr>
          </thead>
          <tbody>
            {fields.map((field) => (
              <tr key={field} className="border-t border-border align-top">
                <th
                  scope="row"
                  className="px-3 py-2 text-left font-mono text-mono-small font-normal text-ink"
                >
                  {field}
                </th>
                {before && (
                  <td className="px-3 py-2 break-all text-ink">
                    {field in before ? show(before[field]) : <Missing />}
                  </td>
                )}
                {after && (
                  <td className="px-3 py-2 break-all text-ink">
                    {field in after ? show(after[field]) : <Missing />}
                  </td>
                )}
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </section>
  );
}
