import type { Metadata } from "next";

import { InviteForm } from "./invite-form";

// Not a rail destination, so it sets its own title instead of reading nav.ts (spec 0011).
export const metadata: Metadata = { title: "Join" };

/** `/console/invite/#<token>`: an invited person joins here, signed in or not (spec 0011, AC-17). */
export default function InvitePage() {
  return <InviteForm />;
}
