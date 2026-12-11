"use client";

import { useSearchParams } from "next/navigation";

import { FilesTab } from "./files/files-tab";
import { StorageLanding } from "./landing";

/** `/console/project/storage/` (spec 0052, AC-7, AC-9): the bucket list without `?bucket=`, the Files tab with it. */
export function StorageRoute() {
  return useSearchParams().get("bucket") ? <FilesTab /> : <StorageLanding />;
}
