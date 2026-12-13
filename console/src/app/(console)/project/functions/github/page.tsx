import type { Metadata } from "next";

import { GitHubTab } from "@/functions/github/github-tab";
import { functionsNav } from "@/shell/nav";

export const metadata: Metadata = { title: functionsNav.github.title };

export default function Page() {
  return <GitHubTab />;
}
