import type { ReactNode } from "react";

import { StorageFrame } from "@/storage/storage-frame";

/** The Storage area (spec 0052): every page sits beside the Buckets panel. */
export default function StorageLayout({ children }: { children: ReactNode }) {
  return <StorageFrame>{children}</StorageFrame>;
}
