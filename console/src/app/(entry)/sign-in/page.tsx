import type { Metadata } from "next";

import { EntryCard } from "@/auth/entry-frame";

import { SignInForm } from "./sign-in-form";

// Not a rail destination, so it sets its own title instead of reading nav.ts (spec 0010).
export const metadata: Metadata = { title: "Sign in" };

/** `/console/sign-in/`: every console page leads here when nobody is signed in. */
export default function SignInPage() {
  return (
    <EntryCard
      title="Sign in"
      headingId="sign-in-heading"
      description="Sign in to manage the projects on this Orvano instance."
    >
      <SignInForm />
    </EntryCard>
  );
}
