"use client";

import { SearchX, Users as UsersIcon, X } from "lucide-react";
import Link from "next/link";
import { useRouter, useSearchParams } from "next/navigation";
import { useEffect, useId, useMemo, useRef, useState } from "react";

import type { User } from "@orvano/management";

import { AuthTabs } from "@/auth-email/auth-tabs";
import { EmptyState } from "@/components/empty-state";
import { PageHeader } from "@/components/page-header";
import { Button } from "@/components/ui/button";
import { FieldError } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
  TableScroll,
} from "@/components/ui/table";
import { formatDate } from "@/members/members";
import { LoadFailed, MembersLoading } from "@/members/members-table";
import { authNav, serviceNav } from "@/shell/nav";
import { useGuardedProjectId } from "@/shell/project-guard";

import { LabelChips, MethodList, StatusBadge, userHref } from "./user-parts";
import {
  hasUserFilters,
  parseUserFilters,
  useUsersQuery,
  usersAddress,
  type UserFilters,
} from "./users";

const item = serviceNav.auth;
const route = authNav.users.route;

/**
 * `/console/project/auth/` (spec 0027, AC-17): the project's users, the landing Auth tab. The search, the label and
 * the status filter live in the page address (`q`, `label`, `status`), so a reload or a shared link shows the same
 * list; a filter that breaks its rule shows its message and sends no call.
 */
export function UsersPage() {
  const project = useGuardedProjectId();
  const router = useRouter();
  const params = useSearchParams();
  const { filters, errors } = useMemo(
    () => parseUserFilters(new URLSearchParams(params.toString())),
    [params],
  );
  const valid = errors.q === undefined && errors.label === undefined;
  const list = useUsersQuery(project, filters, valid);
  const users = list.data?.pages.flatMap((page) => page.data) ?? [];

  const navigate = (next: UserFilters) => {
    router.replace(usersAddress(route, project, next), { scroll: false });
  };

  return (
    <div className="mx-auto flex w-full max-w-7xl flex-col gap-6">
      <PageHeader title={item.title} description={item.description} />
      <AuthTabs project={project} />
      <UserFilterBar filters={filters} errors={errors} onChange={navigate} />
      {!valid ? (
        <p className="text-body text-ink-muted">
          Fix the highlighted filter to see users.
        </p>
      ) : list.isPending ? (
        <MembersLoading label="Loading users" />
      ) : list.isError ? (
        <LoadFailed error={list.error} retry={() => void list.refetch()} />
      ) : users.length === 0 ? (
        hasUserFilters(filters) ? (
          <EmptyState
            icon={SearchX}
            title="No users match these filters."
            action={
              <Button variant="secondary" onClick={() => navigate({})}>
                Clear filters
              </Button>
            }
          >
            Try another part of the email, a whole user ID, or fewer filters.
          </EmptyState>
        ) : (
          <EmptyState icon={UsersIcon} title="No users yet.">
            Users show here once they sign up in your app, or once your backend
            creates them with a server key.
          </EmptyState>
        )
      ) : (
        <div className="flex flex-col gap-3">
          <UsersTable project={project} users={users} />
          {list.hasNextPage && (
            <div>
              <Button
                variant="secondary"
                disabled={list.isFetchingNextPage}
                onClick={() => void list.fetchNextPage()}
              >
                Load more
              </Button>
            </div>
          )}
        </div>
      )}
    </div>
  );
}

/**
 * The search box, the label filter and the status filter. A text field applies on Enter or when it loses focus; the
 * status applies at once.
 */
function UserFilterBar({
  filters,
  errors,
  onChange,
}: {
  filters: UserFilters;
  errors: { q?: string; label?: string };
  onChange: (next: UserFilters) => void;
}) {
  const id = useId();
  const [q, setQ] = useState(filters.q ?? "");
  const [label, setLabel] = useState(filters.label ?? "");
  // The filters the last change asked for, ahead of the address catching up (a blur, then Enter).
  const latest = useRef(filters);

  // The address changed (Clear filters, back, a shared link): the fields follow it.
  const [shown, setShown] = useState(filters);
  if (shown !== filters) {
    setShown(filters);
    setQ(filters.q ?? "");
    setLabel(filters.label ?? "");
  }
  useEffect(() => {
    latest.current = filters;
  }, [filters]);

  const apply = (changes: Partial<UserFilters>) => {
    const next: UserFilters = { ...latest.current, ...changes };
    for (const key of Object.keys(next) as (keyof UserFilters)[]) {
      if (next[key] === undefined || next[key] === "") {
        delete next[key];
      }
    }
    if (
      next.q === latest.current.q &&
      next.label === latest.current.label &&
      next.status === latest.current.status
    ) {
      return;
    }
    latest.current = next;
    onChange(next);
  };

  const applyText = () =>
    apply({
      q: q.trim() || undefined,
      label: label.trim() || undefined,
    });

  return (
    <form
      role="search"
      aria-label="Filter users"
      noValidate
      onSubmit={(event) => {
        event.preventDefault();
        applyText();
      }}
      className="flex flex-wrap items-start gap-3"
    >
      <div className="flex min-w-0 flex-1 basis-64 flex-col gap-1">
        <Label htmlFor={`${id}-q`}>Search</Label>
        <Input
          id={`${id}-q`}
          type="search"
          value={q}
          placeholder="Email or user ID"
          autoComplete="off"
          spellCheck={false}
          aria-invalid={errors.q ? true : undefined}
          aria-describedby={`${id}-q-error`}
          onChange={(event) => setQ(event.target.value)}
          onBlur={applyText}
        />
        <FieldError id={`${id}-q-error`}>{errors.q}</FieldError>
      </div>
      <div className="flex w-48 flex-col gap-1">
        <Label htmlFor={`${id}-label`}>Label</Label>
        <Input
          id={`${id}-label`}
          value={label}
          placeholder="Like pro"
          autoComplete="off"
          spellCheck={false}
          aria-invalid={errors.label ? true : undefined}
          aria-describedby={`${id}-label-error`}
          onChange={(event) => setLabel(event.target.value)}
          onBlur={applyText}
        />
        <FieldError id={`${id}-label-error`}>{errors.label}</FieldError>
      </div>
      <div className="flex w-40 flex-col gap-1">
        <Label htmlFor={`${id}-status`}>Status</Label>
        <Select
          value={filters.status ?? "all"}
          onValueChange={(value) =>
            apply({
              status:
                value === "active" || value === "blocked" ? value : undefined,
            })
          }
        >
          <SelectTrigger id={`${id}-status`} className="w-full">
            <SelectValue />
          </SelectTrigger>
          <SelectContent>
            <SelectItem value="all">All users</SelectItem>
            <SelectItem value="active">Active</SelectItem>
            <SelectItem value="blocked">Blocked</SelectItem>
          </SelectContent>
        </Select>
      </div>
      {/* Enter in a text field submits; the button is there for pointer users. */}
      <div className="flex gap-2 self-start pt-6">
        <Button type="submit" variant="secondary">
          Search
        </Button>
        {hasUserFilters(filters) && (
          <Button
            type="button"
            variant="ghost"
            onClick={() => {
              latest.current = {};
              setQ("");
              setLabel("");
              onChange({});
            }}
          >
            <X aria-hidden="true" />
            Clear filters
          </Button>
        )}
      </div>
    </form>
  );
}

function UsersTable({ project, users }: { project: string; users: User[] }) {
  const router = useRouter();
  return (
    <TableScroll label="Users">
      <Table>
        <caption className="sr-only">Users of this project</caption>
        <TableHeader>
          <TableRow className="hover:bg-transparent">
            <TableHead scope="col">User</TableHead>
            <TableHead scope="col">Sign in methods</TableHead>
            <TableHead scope="col">Labels</TableHead>
            <TableHead scope="col">Status</TableHead>
            <TableHead scope="col">Created</TableHead>
            <TableHead scope="col">Last sign in</TableHead>
          </TableRow>
        </TableHeader>
        <TableBody>
          {users.map((user) => {
            const href = userHref(project, user.id);
            return (
              <TableRow
                key={user.id}
                className="cursor-pointer"
                onClick={(event) => {
                  // The link in the first cell opens it for the keyboard; a click anywhere else on the row does too.
                  if (!(event.target as HTMLElement).closest("a")) {
                    router.push(href);
                  }
                }}
              >
                <TableCell className="align-top">
                  <div className="flex min-w-0 flex-col gap-0.5">
                    <Link
                      href={href}
                      className="w-fit rounded-sm font-medium break-all text-ink underline-offset-4 outline-none hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2"
                    >
                      {user.email ?? (
                        <span className="text-ink-muted italic">No email</span>
                      )}
                    </Link>
                    <span className="font-mono text-caption text-ink-muted">
                      {user.id}
                    </span>
                  </div>
                </TableCell>
                <TableCell className="align-top">
                  <MethodList user={user} />
                </TableCell>
                <TableCell className="align-top">
                  <LabelChips labels={user.labels} />
                </TableCell>
                <TableCell className="align-top">
                  <StatusBadge blocked={user.blocked} />
                </TableCell>
                <TableCell className="align-top whitespace-nowrap text-ink-muted">
                  <time dateTime={user.created_at}>
                    {formatDate(user.created_at)}
                  </time>
                </TableCell>
                <TableCell className="align-top whitespace-nowrap text-ink-muted">
                  {user.last_sign_in_at ? (
                    <time dateTime={user.last_sign_in_at}>
                      {formatDate(user.last_sign_in_at)}
                    </time>
                  ) : (
                    "Never"
                  )}
                </TableCell>
              </TableRow>
            );
          })}
        </TableBody>
      </Table>
    </TableScroll>
  );
}
