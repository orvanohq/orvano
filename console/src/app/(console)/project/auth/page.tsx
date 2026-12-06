import type { Metadata } from "next";

import { AuthPage } from "@/auth-email/auth-page";
import { serviceNav } from "@/shell/nav";

export const metadata: Metadata = { title: serviceNav.auth.title };

export default function Page() {
  return <AuthPage />;
}
