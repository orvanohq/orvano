"use client";

import { useState } from "react";

import { Button } from "@/components/ui/button";
import type { MemberRole } from "@/lib/api/types";
import { roleLabels } from "@/members/members";

import { hasRole, useRole } from "./roles";

type Drop = { from: MemberRole; to: MemberRole };

/**
 * Says so when your role goes down while the console is open (spec 0011, AC-16). A `403` `auth.role_required` makes
 * the console read the session again, and the controls above your new role disappear with whatever section held the
 * problem; this notice sits above every page, so the reason stays on screen until you dismiss it or your role goes
 * back up.
 */
export function RoleChangeNotice() {
  const role = useRole();
  const [seen, setSeen] = useState(role);
  const [drop, setDrop] = useState<Drop | null>(null);

  // Adjusting state while rendering when the role changes, the React way to react to a changed value.
  if (role !== seen) {
    setSeen(role);
    if (seen && role && !hasRole(role, seen)) {
      setDrop({ from: drop?.from ?? seen, to: role });
    } else if (drop && role && hasRole(role, drop.from)) {
      setDrop(null);
    }
  }

  if (!drop) {
    return null;
  }

  const to = roleLabels[drop.to].toLowerCase();
  const from = roleLabels[drop.from].toLowerCase();
  return (
    <div
      role="alert"
      className="mx-auto mb-6 flex w-full max-w-7xl flex-wrap items-start justify-between gap-3 rounded-md border border-warning bg-warning-subtle p-3 text-small text-ink"
    >
      <div className="flex flex-col gap-1">
        <p className="font-semibold">Your role is now {to}</p>
        <p>
          An admin changed it from {from}, so actions above your role are hidden
          now. Ask an admin on the Members page if you need them back.
        </p>
      </div>
      <Button variant="secondary" size="sm" onClick={() => setDrop(null)}>
        Dismiss
      </Button>
    </div>
  );
}
