import type { Metadata } from "next";

import { DatabaseRoute } from "@/database/database-route";
import { serviceNav } from "@/shell/nav";

export const metadata: Metadata = { title: serviceNav.database.title };

export default function Page() {
  return <DatabaseRoute />;
}
