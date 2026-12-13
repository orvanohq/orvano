import type { Metadata } from "next";

import { SecretsPage } from "@/functions/secrets/secrets-page";
import { functionSecretsPage } from "@/shell/nav";

export const metadata: Metadata = { title: functionSecretsPage.title };

export default function Page() {
  return <SecretsPage />;
}
