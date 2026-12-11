import type { Metadata } from "next";

import { EmailPage } from "@/email/email-page";
import { emailNav } from "@/shell/nav";

export const metadata: Metadata = { title: emailNav.templates.title };

/** `/console/project/email/templates/`: the Templates tab (spec 0056, AC-20). */
export default function Page() {
  return <EmailPage tab="templates" />;
}
