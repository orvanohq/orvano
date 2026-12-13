import { problemText } from "./problems";

/** A failed change in words (spec 0068, AC-19), in an alert beside the control or in its dialog. */
export function ProblemAlert({ error }: { error: unknown }) {
  if (!error) {
    return null;
  }
  const { title, body } = problemText(error);
  return (
    <div
      role="alert"
      className="flex flex-col gap-1 rounded-md border border-danger bg-danger-subtle p-3 text-body text-ink"
    >
      <p className="font-semibold">{title}</p>
      {body && <p>{body}</p>}
    </div>
  );
}
