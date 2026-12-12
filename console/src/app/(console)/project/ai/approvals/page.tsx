import type { Metadata } from "next";
import { Suspense } from "react";

import { ApprovalsPage } from "@/ai/approvals/approvals-page";
import { serviceNav } from "@/shell/nav";

export const metadata: Metadata = { title: serviceNav.ai.title };

// The guard reads `?project=` with `useSearchParams`.
export default function Page() {
  return (
    <Suspense fallback={null}>
      <ApprovalsPage />
    </Suspense>
  );
}
