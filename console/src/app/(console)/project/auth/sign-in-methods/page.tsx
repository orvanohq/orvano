import type { Metadata } from "next";

import { authNav } from "@/shell/nav";
import { SignInMethodsPage } from "@/sign-in-methods/sign-in-methods-page";

export const metadata: Metadata = { title: authNav.signInMethods.title };

export default function Page() {
  return <SignInMethodsPage />;
}
