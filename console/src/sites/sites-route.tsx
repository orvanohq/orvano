import { useSearchParams } from "@/router/navigation";

import { DeploymentsTab } from "./deployments/deployments-tab";
import { SitesLanding } from "./landing";

/** `/console/project/sites/` (spec 0090, AC-1, AC-3): the site list without `?site=`, Deployments with it. */
export function SitesRoute() {
  return useSearchParams().get("site") ? <DeploymentsTab /> : <SitesLanding />;
}
