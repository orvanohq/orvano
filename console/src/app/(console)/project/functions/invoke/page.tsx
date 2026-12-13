import type { Metadata } from "next";

import { InvokeTab } from "@/functions/invoke/invoke-tab";
import { functionsNav } from "@/shell/nav";

export const metadata: Metadata = { title: functionsNav.invoke.title };

export default function Page() {
  return <InvokeTab />;
}
