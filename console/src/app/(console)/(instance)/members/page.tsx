import type { Metadata } from "next";

import { MembersPage } from "@/members/members-page";
import { membersItem } from "@/shell/nav";

export const metadata: Metadata = { title: membersItem.title };

export default function Page() {
  return <MembersPage />;
}
