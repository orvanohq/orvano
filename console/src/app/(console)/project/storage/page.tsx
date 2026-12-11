import type { Metadata } from "next";

import { serviceNav } from "@/shell/nav";
import { StorageRoute } from "@/storage/storage-route";

export const metadata: Metadata = { title: serviceNav.storage.title };

export default function Page() {
  return <StorageRoute />;
}
