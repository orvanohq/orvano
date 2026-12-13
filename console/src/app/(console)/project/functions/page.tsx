import type { Metadata } from "next";

import { FunctionsRoute } from "@/functions/functions-route";
import { serviceNav } from "@/shell/nav";

export const metadata: Metadata = { title: serviceNav.functions.title };

export default function Page() {
  return <FunctionsRoute />;
}
