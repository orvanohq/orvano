import type { Metadata } from "next";

import { storageNav } from "@/shell/nav";
import { RulesTab } from "@/storage/rules-tab";

export const metadata: Metadata = { title: storageNav.rules.title };

export default function Page() {
  return <RulesTab />;
}
