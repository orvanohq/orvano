"use client";

import { useSearchParams } from "next/navigation";

import { DeploymentsTab } from "./deployments/deployments-tab";
import { FunctionsLanding } from "./landing";

/** `/console/project/functions/` (spec 0068, AC-1, AC-3): the function list without `?function=`, Deployments with it. */
export function FunctionsRoute() {
  return useSearchParams().get("function") ? (
    <DeploymentsTab />
  ) : (
    <FunctionsLanding />
  );
}
