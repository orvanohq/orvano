import type { FunctionInfo } from "@orvano/management";

/** The keyword principals an `invoke` list may hold (spec 0062, AC-1): no `owner`. */
export const invokeKeywords = ["any", "guests", "users"] as const;

/** Who may call, in a few words (spec 0068, AC-11): for the function list and the Settings summary. */
export function invokeSummary(invoke: FunctionInfo["invoke"]): string {
  if (invoke.length === 0) {
    return "Only servers";
  }
  if (invoke.includes("any")) {
    return "Anyone";
  }
  const parts: string[] = [];
  if (invoke.includes("guests")) {
    parts.push("Guests");
  }
  if (invoke.includes("users")) {
    parts.push("Signed in users");
  }
  const labels = invoke.filter((p) => p.startsWith("label:")).length;
  const users = invoke.filter((p) => p.startsWith("user:")).length;
  if (labels > 0) {
    parts.push(labels === 1 ? "1 label" : `${labels} labels`);
  }
  if (users > 0) {
    parts.push(users === 1 ? "1 user" : `${users} users`);
  }
  return parts.join(", ");
}
