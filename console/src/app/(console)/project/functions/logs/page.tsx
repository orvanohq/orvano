import type { Metadata } from "next";

import { LogsTab } from "@/functions/logs/logs-tab";
import { functionsNav } from "@/shell/nav";

export const metadata: Metadata = { title: functionsNav.logs.title };

export default function Page() {
  return <LogsTab />;
}
