import {
  Bot,
  Cog,
  KeyRound,
  User,
  UserRound,
  UserX,
  type LucideIcon,
} from "lucide-react";

import type { AuditEvent } from "./audit-events";
import type { AuditActorType } from "./filters";

/** Each actor type's label and icon. The label is always shown as text, never by colour alone (AC-20). */
export const actorTypeLabels: Record<
  AuditActorType,
  { label: string; icon: LucideIcon }
> = {
  account: { label: "Member", icon: User },
  api_key: { label: "API key", icon: KeyRound },
  agent: { label: "Agent", icon: Bot },
  user: { label: "App user", icon: UserRound },
  system: { label: "System", icon: Cog },
  anonymous: { label: "Not signed in", icon: UserX },
};

/** The actor's type as text with its icon, then the stored name. System and anonymous rows have no name. */
export function ActorLabel({ actor }: { actor: AuditEvent["actor"] }) {
  const { label, icon: Icon } = actorTypeLabels[actor.type];
  return (
    <span className="flex min-w-0 flex-wrap items-center gap-x-2 gap-y-0.5 sm:flex-nowrap">
      <span className="inline-flex shrink-0 items-center gap-1 rounded-sm bg-surface-subtle px-1.5 py-0.5 text-caption text-ink">
        <Icon aria-hidden="true" className="size-3.5" />
        {label}
      </span>
      {actor.name && (
        <span className="max-w-full truncate text-ink" title={actor.name}>
          {actor.name}
        </span>
      )}
    </span>
  );
}
