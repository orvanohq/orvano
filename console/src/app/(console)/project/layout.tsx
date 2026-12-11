import { ProjectGuard } from "@/shell/project-guard";
import { UploadTray } from "@/storage/uploads/upload-tray";

/**
 * Project pages read the project from `?project=` and render nothing without a valid one. The upload tray sits here,
 * so uploads stay while you move between project pages (spec 0052, AC-15).
 */
export default function ProjectLayout({ children }: LayoutProps<"/project">) {
  return (
    <>
      <ProjectGuard>{children}</ProjectGuard>
      <UploadTray />
    </>
  );
}
