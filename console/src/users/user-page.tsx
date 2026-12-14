import { ArrowLeft, UserX } from "lucide-react";
import { Link, useSearchParams } from "@/router/navigation";
import { useId, useRef, type ReactNode } from "react";
import { OrvanoApiError } from "orvano";

import type { User } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { CopyButton } from "@/components/copy-button";
import { EmptyState } from "@/components/empty-state";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { LoadFailed, MembersLoading } from "@/members/members-table";
import { SettingsSection } from "@/project-settings/settings-section";
import { authNav } from "@/shell/nav";
import { useGuardedProjectId } from "@/shell/project-guard";
import { projectHref } from "@/shell/project-id";

import {
  BlockSection,
  DeleteUserSection,
  IdentitiesSection,
  SessionsSection,
} from "./user-access";
import { LabelChips, MethodList, StatusBadge } from "./user-parts";
import { EmailSection, LabelsSection, PasswordSection } from "./user-sections";
import { formatTime, useUserQuery, userIdPattern } from "./users";

/**
 * `/console/project/auth/user/?project=…&user=…` (spec 0027, AC-18): one user, with every change a developer can make.
 * A viewer sees the same page with the controls off. An ID that is malformed or names no user of the project shows a
 * not found state with a link back to Users.
 */
export function UserPage() {
  const project = useGuardedProjectId();
  const params = useSearchParams();
  const user = params.get("user");
  if (user === null || !userIdPattern.test(user)) {
    return <UserNotFound project={project} />;
  }
  return <UserLoader key={user} project={project} user={user} />;
}

function UserLoader({ project, user }: { project: string; user: string }) {
  const query = useUserQuery(project, user);
  if (
    query.error instanceof OrvanoApiError &&
    query.error.code === "user.not_found"
  ) {
    return <UserNotFound project={project} />;
  }
  return (
    <Frame project={project}>
      {query.isPending ? (
        <MembersLoading label="Loading the user" />
      ) : query.isError ? (
        <LoadFailed error={query.error} retry={() => void query.refetch()} />
      ) : (
        <UserDetail project={project} user={query.data} />
      )}
    </Frame>
  );
}

function BackLink({ project }: { project: string }) {
  return (
    <Link
      href={projectHref(authNav.users.route, project)}
      className="inline-flex w-fit items-center gap-1.5 rounded-sm text-small font-medium text-ink-muted outline-none hover:text-ink focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2"
    >
      <ArrowLeft aria-hidden="true" className="size-4" />
      Users
    </Link>
  );
}

function Frame({
  project,
  children,
}: {
  project: string;
  children: ReactNode;
}) {
  return (
    <div className="mx-auto flex w-full max-w-7xl flex-col gap-6">
      <BackLink project={project} />
      {children}
    </div>
  );
}

function UserNotFound({ project }: { project: string }) {
  return (
    <Frame project={project}>
      <h1 tabIndex={-1} className="sr-only outline-none">
        User not found
      </h1>
      <EmptyState
        icon={UserX}
        title="This user was not found."
        action={
          <Button asChild variant="secondary">
            <Link href={projectHref(authNav.users.route, project)}>
              Back to users
            </Link>
          </Button>
        }
      >
        The user may have been deleted, or the link names a user of another
        project.
      </EmptyState>
    </Frame>
  );
}

function UserDetail({ project, user }: { project: string; user: User }) {
  const canEdit = hasRole(useRole(), "developer");
  // Where focus goes when a dialog's opener is gone (a Remove or End button whose row left).
  const heading = useRef<HTMLHeadingElement>(null);
  const fallback = () => heading.current;

  return (
    <>
      <header className="flex flex-wrap items-start justify-between gap-4">
        <div className="flex min-w-0 flex-col gap-1">
          <h1
            ref={heading}
            tabIndex={-1}
            className="text-h1 break-all text-ink outline-none"
          >
            {user.email ?? "User with no email"}
          </h1>
          <p className="text-body text-ink-muted">
            One user of this project: how they sign in, their labels and
            sessions.
          </p>
        </div>
        <StatusBadge blocked={user.blocked} />
      </header>
      {!canEdit && (
        <p className="rounded-md border border-border bg-surface-subtle p-3 text-small text-ink">
          You can read this user. Developers and admins can change them.
        </p>
      )}
      <DetailsSection user={user} />
      <LabelsSection project={project} user={user} canEdit={canEdit} />
      <EmailSection project={project} user={user} canEdit={canEdit} />
      <PasswordSection project={project} user={user} canEdit={canEdit} />
      <IdentitiesSection
        project={project}
        user={user}
        canEdit={canEdit}
        fallback={fallback}
      />
      <SessionsSection
        project={project}
        user={user}
        canEdit={canEdit}
        fallback={fallback}
      />
      <BlockSection project={project} user={user} canEdit={canEdit} />
      <DeleteUserSection project={project} user={user} canEdit={canEdit} />
    </>
  );
}

function Row({ term, children }: { term: string; children: ReactNode }) {
  return (
    <div className="grid gap-1 py-2 sm:grid-cols-[10rem_minmax(0,1fr)] sm:gap-4">
      <dt className="text-small font-medium text-ink-muted">{term}</dt>
      <dd className="min-w-0 text-body text-ink">{children}</dd>
    </div>
  );
}

function DetailsSection({ user }: { user: User }) {
  const id = useId();
  return (
    <SettingsSection
      id={`${id}-title`}
      title="Details"
      description="Who the user is and how they sign in."
    >
      <dl className="flex flex-col divide-y divide-border">
        <Row term="User ID">
          <span className="inline-flex items-center gap-1">
            <code className="font-mono text-mono break-all">{user.id}</code>
            <CopyButton value={user.id} label="Copy user ID" />
          </span>
        </Row>
        <Row term="Email">
          {user.email ? (
            <span className="inline-flex flex-wrap items-center gap-2">
              <span className="break-all">{user.email}</span>
              <Badge variant={user.email_verified ? "success" : "warning"} dot>
                {user.email_verified ? "Verified" : "Not verified"}
              </Badge>
            </span>
          ) : (
            <span className="text-ink-muted">No email</span>
          )}
        </Row>
        <Row term="Password">
          {user.has_password
            ? user.password_changed_at
              ? `Set on ${formatTime(user.password_changed_at)}`
              : "Set"
            : "Not set"}
        </Row>
        <Row term="Sign in methods">
          <MethodList user={user} />
        </Row>
        <Row term="Labels">
          <LabelChips labels={user.labels} />
        </Row>
        <Row term="Created">
          <time dateTime={user.created_at}>{formatTime(user.created_at)}</time>
        </Row>
        <Row term="Last sign in">
          {user.last_sign_in_at ? (
            <time dateTime={user.last_sign_in_at}>
              {formatTime(user.last_sign_in_at)}
            </time>
          ) : (
            "Never"
          )}
        </Row>
        {user.blocked && user.blocked_at && (
          <Row term="Blocked since">
            <time dateTime={user.blocked_at}>
              {formatTime(user.blocked_at)}
            </time>
          </Row>
        )}
      </dl>
    </SettingsSection>
  );
}
