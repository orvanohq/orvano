import type { Metadata } from "next";

import { SqlPage } from "@/database/sql/sql-page";
import { databaseNav } from "@/shell/nav";

export const metadata: Metadata = { title: databaseNav.sql.title };

export default function Page() {
  return <SqlPage />;
}
