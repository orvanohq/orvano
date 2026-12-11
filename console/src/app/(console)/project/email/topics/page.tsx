import type { Metadata } from "next";

import { EmailPage } from "@/email/email-page";
import { emailNav } from "@/shell/nav";

export const metadata: Metadata = { title: emailNav.topics.title };

/** `/console/project/email/topics/`: the Topics tab (spec 0054, AC-27). */
export default function Page() {
  return <EmailPage tab="topics" />;
}
