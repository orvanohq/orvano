import type { Metadata } from "next";

import { IndexesPage } from "@/database/table-pages";
import { databaseNav } from "@/shell/nav";

export const metadata: Metadata = { title: databaseNav.indexes.title };

export default function Page() {
  return <IndexesPage />;
}
