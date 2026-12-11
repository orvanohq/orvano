import type { Metadata } from "next";
import { Suspense } from "react";

import { EmailPage } from "@/email/email-page";
import { emailNav } from "@/shell/nav";

export const metadata: Metadata = { title: emailNav.log.title };

// The filters live in the page address (`?send_id=` and the others), read with `useSearchParams`.
/** `/console/project/email/log/`: the Log tab (spec 0056, AC-20). */
export default function Page() {
  return (
    <Suspense fallback={null}>
      <EmailPage tab="log" />
    </Suspense>
  );
}
