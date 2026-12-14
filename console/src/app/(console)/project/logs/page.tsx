import type { Metadata } from "next";
import { Suspense } from "react";

import { LogsPage } from "@/logs/logs-page";
import { serviceNav } from "@/shell/nav";

export const metadata: Metadata = { title: serviceNav.logs.title };

// Every filter, the order and the mode live in the address, read with `useSearchParams` (spec 0071, AC-3).
export default function Page() {
  return (
    <Suspense fallback={null}>
      <LogsPage />
    </Suspense>
  );
}
