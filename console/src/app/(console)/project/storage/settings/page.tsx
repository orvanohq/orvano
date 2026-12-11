import type { Metadata } from "next";

import { storageNav } from "@/shell/nav";
import { SettingsTab } from "@/storage/settings-tab";

export const metadata: Metadata = { title: storageNav.settings.title };

export default function Page() {
  return <SettingsTab />;
}
