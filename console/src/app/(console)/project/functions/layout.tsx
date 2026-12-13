import type { ReactNode } from "react";

import { FunctionsFrame } from "@/functions/functions-frame";

/** The Functions area (spec 0068): every page sits beside the Functions panel. */
export default function FunctionsLayout({ children }: { children: ReactNode }) {
  return <FunctionsFrame>{children}</FunctionsFrame>;
}
