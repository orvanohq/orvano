import { EntryCard } from "@/auth/entry-frame";

import { SignInForm } from "./sign-in-form";

/** `/console/sign-in/`: every console page leads here when nobody is signed in. */
export function SignInPage() {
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
