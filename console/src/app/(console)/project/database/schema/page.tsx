import type { Metadata } from "next";

import { SchemaPage } from "@/database/table-pages";
import { databaseNav } from "@/shell/nav";

export const metadata: Metadata = { title: databaseNav.schema.title };

export default function Page() {
  return <SchemaPage />;
}
