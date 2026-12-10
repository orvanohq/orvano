import type { Metadata } from "next";

import { RealtimePage } from "@/realtime/realtime-page";
import { serviceNav } from "@/shell/nav";

export const metadata: Metadata = { title: serviceNav.realtime.title };

export default function Page() {
  return <RealtimePage />;
}
