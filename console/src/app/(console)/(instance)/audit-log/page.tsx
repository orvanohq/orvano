import type { Metadata } from "next";
import { Suspense } from "react";

import { AuditLogPage } from "@/audit-log/audit-log-page";
import { auditLogItem } from "@/shell/nav";

export const metadata: Metadata = { title: auditLogItem.title };

// The page reads its filters from the address (useSearchParams), so it renders inside Suspense in a static export.
export default function Page() {
  return (
    <Suspense>
      <AuditLogPage />
    </Suspense>
  );
}
