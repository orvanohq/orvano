import type { Metadata } from "next";

import { EmailPage } from "@/email/email-page";
import { emailNav } from "@/shell/nav";

export const metadata: Metadata = { title: emailNav.send.title };

/** `/console/project/email/`: the Send tab (spec 0054, AC-27). */
export default function Page() {
  return <EmailPage tab="send" />;
}
