import type { Metadata } from "next";

import { ResetPasswordForm } from "./reset-password-form";

// Not a rail destination, so it sets its own title instead of reading nav.ts (spec 0024).
export const metadata: Metadata = { title: "Choose a new password" };

/** `/console/reset-password/#<token>`: set a new password from an emailed link, signed in or not (spec 0024, AC-18). */
export default function ResetPasswordPage() {
  return <ResetPasswordForm />;
}
