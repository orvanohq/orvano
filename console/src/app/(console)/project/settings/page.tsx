import type { Metadata } from "next";

import { SettingsPage } from "@/project-settings/settings-page";
import { serviceNav } from "@/shell/nav";

export const metadata: Metadata = { title: serviceNav.settings.title };

export default function Page() {
  return <SettingsPage />;
}
