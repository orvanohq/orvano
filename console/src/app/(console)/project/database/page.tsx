import type { Metadata } from "next";

import { DatabaseLanding } from "@/database/landing";
import { serviceNav } from "@/shell/nav";

export const metadata: Metadata = { title: serviceNav.database.title };

export default function Page() {
  return <DatabaseLanding />;
}
