import type { Metadata } from "next";

import { UnsubscribeCard } from "./unsubscribe-card";

// Not a rail destination, so it sets its own title instead of reading nav.ts (spec 0054).
export const metadata: Metadata = { title: "Unsubscribe" };

/** `/console/unsubscribe/#token=…`: leave a topic from the link in its email, with no sign in (spec 0054, AC-20). */
export default function UnsubscribePage() {
  return <UnsubscribeCard />;
}
