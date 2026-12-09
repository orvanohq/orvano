"use client";

import { useSearchParams } from "next/navigation";

import { DatabaseLanding } from "./landing";
import { RowsPage } from "./rows/rows-page";

/** `/console/project/database/` (spec 0037, AC-1): the table list without `?table=`, the Rows tab with it. */
export function DatabaseRoute() {
  return useSearchParams().get("table") ? <RowsPage /> : <DatabaseLanding />;
}
