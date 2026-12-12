import type { Metadata } from "next";

import { serviceNav } from "@/shell/nav";
import { WebhooksPage } from "@/webhooks/webhooks-page";

export const metadata: Metadata = { title: serviceNav.webhooks.title };

export default function Page() {
  return <WebhooksPage />;
}
