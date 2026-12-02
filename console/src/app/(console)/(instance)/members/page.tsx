import type { Metadata } from "next";

import { PageHeader } from "@/components/page-header";
import { MembersTable } from "@/members/members-table";
import { membersItem } from "@/shell/nav";

export const metadata: Metadata = { title: membersItem.title };

export default function Page() {
  return (
    <div className="mx-auto flex w-full max-w-7xl flex-col gap-6">
      <PageHeader
        title={membersItem.title}
        description={membersItem.description}
      />
      <MembersTable />
    </div>
  );
}
