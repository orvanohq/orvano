import type { Metadata } from "next";
import { Suspense } from "react";

import { authUserPage } from "@/shell/nav";
import { UserPage } from "@/users/user-page";

export const metadata: Metadata = { title: authUserPage.title };

// The user comes from `?user=` (a static export has no dynamic segments), read with `useSearchParams`.
export default function Page() {
  return (
    <Suspense fallback={null}>
      <UserPage />
    </Suspense>
  );
}
