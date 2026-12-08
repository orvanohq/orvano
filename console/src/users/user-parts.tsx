import { CircleUserRound, KeyRound, Mail, type LucideIcon } from "lucide-react";

import type { User } from "@orvano/management";

import { Badge } from "@/components/ui/badge";
import { authUserPage } from "@/shell/nav";

import { methodsOf, type UserMethod } from "./users";

/** The user page's address: `/project/auth/user/?project=…&user=…` (spec 0027, AC-18). */
export function userHref(project: string, user: string): string {
  return `${authUserPage.route}?${new URLSearchParams({ project, user }).toString()}`;
}

const methodWords: Record<UserMethod, { icon: LucideIcon; text: string }> = {
  password: { icon: KeyRound, text: "Password" },
  email: { icon: Mail, text: "Magic link, passcode" },
  google: { icon: CircleUserRound, text: "Google" },
  apple: { icon: CircleUserRound, text: "Apple" },
  other: { icon: CircleUserRound, text: "Other provider" },
};

/** The ways a user can sign in, each as an icon and its words. */
export function MethodList({ user }: { user: User }) {
  const methods = methodsOf(user);
  if (methods.length === 0) {
    return <span className="text-ink-muted">None</span>;
  }
  return (
    <ul className="flex flex-col gap-1">
      {methods.map((method) => {
        const { icon: Icon, text } = methodWords[method];
        return (
          <li
            key={method}
            className="inline-flex items-center gap-1.5 whitespace-nowrap text-ink"
          >
            <Icon aria-hidden="true" className="size-4 text-ink-muted" />
            {text}
          </li>
        );
      })}
    </ul>
  );
}

/** A user's labels as chips, or "None". */
export function LabelChips({ labels }: { labels: readonly string[] }) {
  if (labels.length === 0) {
    return <span className="text-ink-muted">None</span>;
  }
  return (
    <ul className="flex flex-wrap gap-1" aria-label="Labels">
      {labels.map((label) => (
        <li key={label}>
          <Badge variant="brand" className="font-mono">
            {label}
          </Badge>
        </li>
      ))}
    </ul>
  );
}

/** A user's status in words: Blocked or Active, never colour alone. */
export function StatusBadge({ blocked }: { blocked: boolean }) {
  return blocked ? (
    <Badge variant="danger" dot>
      Blocked
    </Badge>
  ) : (
    <Badge variant="neutral">Active</Badge>
  );
}
