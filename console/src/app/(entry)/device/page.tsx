import type { Metadata } from "next";

import { DeviceApproval } from "./device-approval";

// Not a rail destination, so it sets its own title instead of reading nav.ts (spec 0031).
export const metadata: Metadata = { title: "Approve a CLI sign in" };

/** `/console/device/`: type the code `orvano login` shows, then approve or deny that CLI (spec 0031, AC-6). */
export default function DevicePage() {
  return <DeviceApproval />;
}
