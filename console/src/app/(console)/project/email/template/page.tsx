import type { Metadata } from "next";
import { Suspense } from "react";

import { EmailPage } from "@/email/email-page";
import { emailTemplatePage } from "@/shell/nav";

export const metadata: Metadata = { title: emailTemplatePage.title };

// The template comes from `?key=` (a static export has no dynamic segments), read with `useSearchParams`.
/** `/console/project/email/template/?key=`: one template's editor (spec 0056, AC-20). */
export default function Page() {
  return (
    <Suspense fallback={null}>
      <EmailPage tab="template" />
    </Suspense>
  );
}
