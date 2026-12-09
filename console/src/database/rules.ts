import type { TableRules } from "@orvano/management";

import { labelPattern, userIdPattern } from "@/users/users";

/** The four table actions, in the order the page and the change lines show them (spec 0030). */
export const ruleActions = ["read", "create", "update", "delete"] as const;
export type RuleAction = (typeof ruleActions)[number];

/** Each action's name for people. */
export const actionLabels: Record<RuleAction, string> = {
  read: "Read",
  create: "Create",
  update: "Update",
  delete: "Delete",
};

/** The four keyword principals, in spec 0030's order. */
export const keywordPrincipals = ["any", "guests", "users", "owner"] as const;
export type KeywordPrincipal = (typeof keywordPrincipals)[number];

/** Each keyword principal's checkbox label and its one line explanation (AC-8). */
export const keywordLabels: Record<
  KeywordPrincipal,
  { label: string; short: string; help: string }
> = {
  any: {
    label: "Anyone",
    short: "anyone",
    help: "Every caller, signed in or not.",
  },
  guests: {
    label: "Signed out visitors",
    short: "signed out visitors",
    help: "Callers with no app user, including agent tokens without the admin scope.",
  },
  users: {
    label: "Signed in users",
    short: "signed in users",
    help: "Any signed in app user. This is as open as your sign up is.",
  },
  owner: {
    label: "The row's owner",
    short: "the row's owner",
    help: "The user whose ID is in the row's owner_id. On create, the user the new row is for.",
  },
};

/** At most this many principals per action (spec 0030, AC-2). */
export const maxPrincipals = 50;

export { labelPattern, userIdPattern };

/** The principal kinds a person adds by typing. */
export type ListKind = "label" | "user";

/** Whether `principal` is one of the four keywords. */
export function isKeyword(principal: string): principal is KeywordPrincipal {
  return (keywordPrincipals as readonly string[]).includes(principal);
}

/** Checks the text typed for a label or a user principal; answers a message, or `null` when it is fine. */
export function checkEntry(kind: ListKind, value: string): string | null {
  if (kind === "label") {
    return labelPattern.test(value)
      ? null
      : "Use 1 to 36 lowercase letters, digits, _ or -, starting with a letter or digit.";
  }
  return userIdPattern.test(value)
    ? null
    : "Use a user ID: usr_ and 26 more letters and digits.";
}

/**
 * Sorts a list the way the server stores it (spec 0030, AC-2): `any`, `guests`, `users`, `owner`, then `user:`
 * entries, then `label:` entries, each sorted by code point.
 */
export function normalize(list: readonly string[]): string[] {
  const keywords = keywordPrincipals.filter((k) => list.includes(k));
  const ordinal = (a: string, b: string) => (a < b ? -1 : a > b ? 1 : 0);
  const users = list.filter((p) => p.startsWith("user:")).sort(ordinal);
  const labels = list.filter((p) => p.startsWith("label:")).sort(ordinal);
  return [...keywords, ...users, ...labels];
}

/** Whether two lists hold the same principals. */
export function sameList(a: readonly string[], b: readonly string[]): boolean {
  const x = normalize(a);
  const y = normalize(b);
  return x.length === y.length && x.every((p, i) => p === y[i]);
}

/** One principal in people words, for the change lines and summaries. */
export function principalWords(principal: string): string {
  return isKeyword(principal) ? keywordLabels[principal].short : principal;
}

/** One action's list in people words: "nobody" when empty. */
export function listWords(list: readonly string[]): string {
  return list.length === 0
    ? "nobody"
    : normalize(list).map(principalWords).join(", ");
}

/** The landing page's rule summary (AC-2): "No rules", else who may read. */
export function rulesSummary(rules: TableRules): string {
  const empty = ruleActions.every((a) => rules[a].length === 0);
  if (empty) {
    return "No rules";
  }
  const words = listWords(rules.read);
  return `Read: ${words.charAt(0).toUpperCase()}${words.slice(1)}`;
}
