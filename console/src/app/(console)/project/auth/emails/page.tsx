import type { Metadata } from "next";

import { AuthPage } from "@/auth-email/auth-page";
import { authNav } from "@/shell/nav";

export const metadata: Metadata = { title: authNav.emails.title };

export default function Page() {
  return <AuthPage />;
}
