import type { Metadata } from "next";

import { InstanceSettingsPage } from "@/instance-settings/instance-settings-page";
import { instanceSettingsItem } from "@/shell/nav";

export const metadata: Metadata = { title: instanceSettingsItem.title };

export default function Page() {
  return <InstanceSettingsPage />;
}
