import type { Metadata } from "next";

import { SecurityPage } from "@/auth-security/security-page";
import { authNav } from "@/shell/nav";

export const metadata: Metadata = { title: authNav.security.title };

export default function Page() {
  return <SecurityPage />;
}
