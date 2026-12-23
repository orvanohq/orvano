import { ReadOnlyNote } from "@/components/read-only-note";
import { UserPlus } from "lucide-react";
import { useState } from "react";

import { hasRole, useRole } from "@/auth/roles";
import { PageHeader } from "@/components/page-header";
import { Button } from "@/components/ui/button";
import { membersItem } from "@/shell/nav";

import { ActionAlert, type ActionProblem } from "./action-alert";
import { InviteDialog } from "./invite-dialog";
import { MembersTable } from "./members-table";
import { PendingInvitations } from "./pending-invitations";
import { Page } from "@/components/page";
import { usePaletteAction } from "@/palette/intent";

/**
 * `/console/members/` (spec 0011, AC-16): the member table for everyone; for an admin also "Invite member", the role
 * pickers, "Remove" and the pending invitations. A failed change shows in one alert above the table.
 */
export function MembersPage() {
  const isAdmin = hasRole(useRole(), "admin");
  const [inviting, setInviting] = useState(false);
  const [problem, setProblem] = useState<ActionProblem | null>(null);
  // The command palette's Invite member opens the same dialog (spec 0088).
  usePaletteAction("members.invite", () => setInviting(true), {
    enabled: isAdmin,
  });

  return (
    <Page width="form">
      <PageHeader
        title={membersItem.title}
        description={membersItem.description}
        actions={
          isAdmin && (
            <Button onClick={() => setInviting(true)}>
              <UserPlus aria-hidden="true" />
              Invite member
            </Button>
          )
        }
      />
      {!isAdmin && (
        <ReadOnlyNote text="You can see who has access. Admins invite people, change roles and remove members." />
      )}
      <ActionAlert problem={problem} />
      <MembersTable onProblem={setProblem} />
      {isAdmin && <PendingInvitations onProblem={setProblem} />}
      {isAdmin && <InviteDialog open={inviting} onOpenChange={setInviting} />}
    </Page>
  );
}
