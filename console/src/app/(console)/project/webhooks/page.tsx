import type { Metadata } from "next";
import { Suspense } from "react";

import { serviceNav } from "@/shell/nav";
import { WebhooksPage } from "@/webhooks/webhooks-page";

export const metadata: Metadata = { title: serviceNav.webhooks.title };

// `?webhook=` opens one endpoint's deliveries and `?status=` filters them, read with `useSearchParams`.
export default function Page() {
  return (
    <Suspense fallback={null}>
      <WebhooksPage />
    </Suspense>
  );
}
