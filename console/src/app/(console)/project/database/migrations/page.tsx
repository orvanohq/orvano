import type { Metadata } from "next";

import { MigrationsPage } from "@/database/migrations/migrations-page";
import { databaseNav } from "@/shell/nav";

export const metadata: Metadata = { title: databaseNav.migrations.title };

export default function Page() {
  return <MigrationsPage />;
}
