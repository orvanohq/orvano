import type { Metadata } from "next";

import { EntryCard } from "@/auth/entry-frame";

import { SetupForm } from "./setup-form";

// Not a rail destination, so it sets its own title instead of reading nav.ts (spec 0010).
export const metadata: Metadata = { title: "Set up Orvano" };

/** `/console/setup/`: the first visit to a fresh instance creates its admin with the setup token from the logs. */
export default function SetupPage() {
  return (
    <EntryCard
      title="Set up Orvano"
      headingId="setup-heading"
      description="Create the admin account for this instance. The setup token in the server logs proves the server is yours."
    >
      <SetupForm />
    </EntryCard>
  );
}
