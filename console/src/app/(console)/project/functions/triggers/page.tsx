import type { Metadata } from "next";

import { TriggersTab } from "@/functions/triggers/triggers-tab";
import { functionsNav } from "@/shell/nav";

export const metadata: Metadata = { title: functionsNav.triggers.title };

export default function Page() {
  return <TriggersTab />;
}
