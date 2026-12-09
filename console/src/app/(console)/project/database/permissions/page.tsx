import type { Metadata } from "next";

import { PermissionsPage } from "@/database/table-pages";
import { databaseNav } from "@/shell/nav";

export const metadata: Metadata = { title: databaseNav.permissions.title };

export default function Page() {
  return <PermissionsPage />;
}
