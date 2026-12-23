import { ReadOnlyNote } from "@/components/read-only-note";
import { announce } from "@/palette/store";
import { LoadMore } from "@/components/load-more";
import { useQueryClient } from "@tanstack/react-query";
import { Pencil, Plus, Trash2 } from "lucide-react";
import { useId, useState } from "react";
import type { Platform } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
  TableScroll,
} from "@/components/ui/table";
import {
  ActionAlert,
  problemOf,
  type ActionProblem,
} from "@/members/action-alert";
import { ConfirmDialog } from "@/members/confirm-dialog";
import { LoadError } from "@/components/states/load-error";
import { loadFailed } from "@/components/states/load-failed";
import { TableSkeleton } from "@/components/states/loading";

import { PlatformDialog } from "./platform-dialog";
import {
  deletePlatform,
  isUnencrypted,
  platformsKey,
  platformTypeLabels,
  usePlatformsQuery,
} from "./platforms";
import { SettingsSection } from "./settings-section";
import { When } from "@/components/when";
import { usePaletteAction } from "@/palette/intent";

/**
 * Platforms (spec 0012, AC-17): the project's registered apps, oldest first, with add, edit and remove for a
 * developer or admin. A web origin on `http://` that is not the machine itself is marked "Not encrypted".
 */
export function PlatformsSection({ project }: { project: string }) {
  const id = useId();
  const canChange = hasRole(useRole(), "developer");
  const platforms = usePlatformsQuery(project);
  const client = useQueryClient();
  const [dialog, setDialog] = useState<{
    open: boolean;
    editing: Platform | null;
  }>({ open: false, editing: null });
  const [removing, setRemoving] = useState<Platform | null>(null);
  const [problem, setProblem] = useState<ActionProblem | null>(null);
  // The command palette's Add platform opens the same dialog (spec 0088).
  usePaletteAction(
    "settings.add_platform",
    () => setDialog({ open: true, editing: null }),
    { enabled: canChange },
  );

  const remove = async (platform: Platform) => {
    setProblem(null);
    try {
      await deletePlatform(project, platform.id);
      await client.invalidateQueries({ queryKey: platformsKey(project) });
      announce("Platform removed.");
    } catch (error) {
      setProblem(problemOf(error));
    }
  };

  const rows = platforms.data?.pages.flatMap((page) => page.data) ?? [];
  return (
    <SettingsSection
      id={`${id}-title`}
      title="Platforms"
      description="The apps allowed to call this project. A web origin here may read the project's answers from a browser."
      actions={
        canChange && (
          <Button
            variant="secondary"
            onClick={() => setDialog({ open: true, editing: null })}
          >
            <Plus aria-hidden="true" />
            Add platform
          </Button>
        )
      }
    >
      {!canChange && (
        <ReadOnlyNote text="You have read access. Developers and admins add, change and remove platforms." />
      )}
      <ActionAlert problem={problem} />
      {platforms.isPending ? (
        <TableSkeleton label="Loading platforms" />
      ) : loadFailed(platforms) ? (
        <LoadError
          error={platforms.error}
          retry={() => void platforms.refetch()}
        />
      ) : rows.length === 0 ? (
        <p className="text-body text-ink-muted">
          {canChange
            ? "No platforms yet. Register your app's address so its pages can call this project."
            : "No platforms yet. The apps allowed to call this project show here."}
        </p>
      ) : (
        <div className="flex flex-col gap-3">
          <TableScroll label="Platforms">
            <Table>
              <caption className="sr-only">Platforms of this project</caption>
              <TableHeader>
                <TableRow className="hover:bg-transparent">
                  <TableHead scope="col">Name</TableHead>
                  <TableHead scope="col">Type</TableHead>
                  <TableHead scope="col">Identifier</TableHead>
                  <TableHead scope="col">Added</TableHead>
                  {canChange && (
                    <TableHead scope="col">
                      <span className="sr-only">Actions</span>
                    </TableHead>
                  )}
                </TableRow>
              </TableHeader>
              <TableBody>
                {rows.map((platform) => (
                  <TableRow key={platform.id}>
                    <TableCell className="font-medium text-ink">
                      {platform.name}
                    </TableCell>
                    <TableCell className="text-ink-muted">
                      {platformTypeLabels[platform.type]}
                    </TableCell>
                    <TableCell>
                      <span className="flex flex-wrap items-center gap-2">
                        <span className="font-mono text-mono-small text-ink">
                          {platform.identifier}
                        </span>
                        {isUnencrypted(platform.type, platform.identifier) && (
                          <Badge variant="warning">Not encrypted</Badge>
                        )}
                      </span>
                    </TableCell>
                    <TableCell className="text-ink-muted">
                      <When value={platform.created_at} />
                    </TableCell>
                    {canChange && (
                      <TableCell>
                        <span className="flex justify-end gap-1">
                          <Button
                            variant="ghost"
                            size="icon-sm"
                            aria-label={`Edit ${platform.name}`}
                            onClick={() =>
                              setDialog({ open: true, editing: platform })
                            }
                          >
                            <Pencil aria-hidden="true" />
                          </Button>
                          <Button
                            variant="ghost"
                            size="icon-sm"
                            aria-label={`Remove ${platform.name}`}
                            onClick={() => setRemoving(platform)}
                          >
                            <Trash2 aria-hidden="true" />
                          </Button>
                        </span>
                      </TableCell>
                    )}
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </TableScroll>
          <LoadMore query={platforms} />
        </div>
      )}
      {canChange && (
        <>
          <PlatformDialog
            key={dialog.editing?.id ?? "new"}
            project={project}
            open={dialog.open}
            editing={dialog.editing}
            onOpenChange={(open) => setDialog((d) => ({ ...d, open }))}
          />
          <ConfirmDialog
            open={removing !== null}
            onOpenChange={(open) => !open && setRemoving(null)}
            title={`Remove ${removing?.name ?? "platform"}?`}
            description="Its pages and apps can no longer read this project's answers from a browser. You can add it again later."
            action="Remove platform"
            destructive
            onConfirm={async () => {
              if (removing) {
                await remove(removing);
              }
            }}
          />
        </>
      )}
    </SettingsSection>
  );
}
