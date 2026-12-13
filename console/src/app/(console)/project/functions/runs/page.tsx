import type { Metadata } from "next";

import { RunsTab } from "@/functions/runs/runs-tab";
import { functionsNav } from "@/shell/nav";

export const metadata: Metadata = { title: functionsNav.runs.title };

export default function Page() {
  return <RunsTab />;
}
