import { Link } from "@/router/navigation";
import { useId } from "react";

import { Button } from "@/components/ui/button";
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
  TableScroll,
} from "@/components/ui/table";
import { roleLabels, useMembersQuery } from "@/members/members";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";

import { SettingsSection } from "./settings-section";

/**
 * Members (spec 0012, AC-17): the organization's members, read only. Roles are organization wide in v1, so the
 * link leads to the Members page, where an admin changes them.
 */
export function MembersSection() {
  const id = useId();
  const members = useMembersQuery();
  const rows = members.data?.pages.flatMap((page) => page.data) ?? [];

  return (
    <SettingsSection
      id={`${id}-title`}
      title="Project members"
      description={
        <>
          Members belong to the whole instance.{" "}
          <Link
            href="/members/"
            className="rounded-sm text-ink underline underline-offset-2 outline-none hover:text-ink-muted focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2 focus-visible:ring-offset-background"
          >
            Manage members
          </Link>
        </>
      }
    >
      {members.isPending ? (
        <TableSkeleton label="Loading members" />
      ) : members.isError ? (
        <LoadError error={members.error} retry={() => void members.refetch()} />
      ) : (
        <div className="flex flex-col gap-3">
          <TableScroll label="Members of this project">
            <Table>
              <caption className="sr-only">
                Members who can reach this project
              </caption>
              <TableHeader>
                <TableRow className="hover:bg-transparent">
                  <TableHead scope="col">Name</TableHead>
                  <TableHead scope="col">Email</TableHead>
                  <TableHead scope="col">Role</TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {rows.map((member) => (
                  <TableRow key={member.id}>
                    <TableCell className="font-medium text-ink">
                      {member.name ?? "A removed member"}
                    </TableCell>
                    <TableCell className="text-ink-muted">
                      {member.email ?? "—"}
                    </TableCell>
                    <TableCell className="text-ink-muted">
                      {roleLabels[member.role]}
                    </TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </TableScroll>
          {members.hasNextPage && (
            <div>
              <Button
                variant="secondary"
                disabled={members.isFetchingNextPage}
                onClick={() => void members.fetchNextPage()}
              >
                Load more
              </Button>
            </div>
          )}
        </div>
      )}
    </SettingsSection>
  );
}
