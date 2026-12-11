import type { Metadata } from "next";

import { EmailPage } from "@/email/email-page";
import { emailNav } from "@/shell/nav";

export const metadata: Metadata = { title: emailNav.smtp.title };

/** `/console/project/email/smtp/`: the project's own SMTP settings (spec 0054, AC-27). */
export default function Page() {
  return <EmailPage tab="smtp" />;
}
