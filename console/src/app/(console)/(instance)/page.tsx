import type { Metadata } from "next";

import { ProjectsPage } from "@/projects/projects-page";
import { projectsItem } from "@/shell/nav";

export const metadata: Metadata = { title: projectsItem.title };

export default function Page() {
  return <ProjectsPage />;
}
