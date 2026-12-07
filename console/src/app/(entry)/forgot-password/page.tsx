import type { Metadata } from "next";

import { ForgotPasswordForm } from "./forgot-password-form";

// Not a rail destination, so it sets its own title instead of reading nav.ts (spec 0024).
export const metadata: Metadata = { title: "Reset your password" };

/** `/console/forgot-password/`: ask for a password reset link by email, signed in or not (spec 0024, AC-18). */
export default function ForgotPasswordPage() {
  return <ForgotPasswordForm />;
}
