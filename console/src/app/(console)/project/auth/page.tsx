import type { Metadata } from "next";

import { authNav } from "@/shell/nav";
import { UsersPage } from "@/users/users-page";

export const metadata: Metadata = { title: authNav.users.title };

export default function Page() {
  return <UsersPage />;
}
