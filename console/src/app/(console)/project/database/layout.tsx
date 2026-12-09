import type { ReactNode } from "react";

import { DatabaseFrame } from "@/database/database-frame";

/** The Database area (spec 0034): every page sits beside the table panel and shares one change flow. */
export default function DatabaseLayout({ children }: { children: ReactNode }) {
  return <DatabaseFrame>{children}</DatabaseFrame>;
}
