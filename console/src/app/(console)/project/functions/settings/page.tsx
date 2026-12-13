import type { Metadata } from "next";

import { SettingsTab } from "@/functions/settings/settings-tab";
import { functionsNav } from "@/shell/nav";

export const metadata: Metadata = { title: functionsNav.settings.title };

export default function Page() {
  return <SettingsTab />;
}
