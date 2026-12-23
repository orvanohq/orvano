import { announce } from "@/palette/store";
import { useQueryClient } from "@tanstack/react-query";
import { useRouter } from "@/router/navigation";
import { useId, useState } from "react";
import { OrvanoApiError, OrvanoNetworkError } from "orvano";
import type { Project } from "@orvano/management";

import { FormAlert, type FormMessage } from "@/auth/form-problems";
import { TypeToConfirm } from "@/components/type-to-confirm";
import { Button } from "@/components/ui/button";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { deleteProject, projectKey, projectsKey } from "@/projects/projects";
import { usePaletteAction } from "@/palette/intent";

import { platformsKey } from "./platforms";
import { SettingsSection } from "./settings-section";

/**
 * Delete project (spec 0012, AC-17), for an admin only: a dialog that says what goes and that it cannot be undone,
 * and enables "Delete project" only while the typed text equals the project's name exactly.
 */
export function DeleteSection({ project }: { project: Project }) {
  const id = useId();
  const router = useRouter();
  const client = useQueryClient();
  const [open, setOpen] = useState(false);
  const [deleting, setDeleting] = useState(false);
  const [message, setMessage] = useState<FormMessage | null>(null);
  // Shown to admins only; the command palette's Delete project opens this same typed confirm (spec 0088).
  usePaletteAction("settings.delete_project", () => setOpen(true), {
    enabled: true,
  });

  const change = (next: boolean) => {
    if (deleting) {
      return;
    }
    setMessage(null);
    setOpen(next);
  };

  const confirm = async () => {
    setMessage(null);
    setDeleting(true);
    try {
      await deleteProject(project.id);
      client.removeQueries({ queryKey: projectKey(project.id) });
      client.removeQueries({ queryKey: platformsKey(project.id) });
      await client.invalidateQueries({ queryKey: projectsKey });
      announce("Project deleted.");
      router.push("/");
    } catch (error) {
      setDeleting(false);
      setMessage(messageFor(error));
    }
  };

  return (
    <SettingsSection
      id={`${id}-title`}
      title="Delete project"
      description="Removes the project's data, platforms, database roles and keys for good."
    >
      <div className="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
        <p className="text-body text-ink">
          Deleting <span className="font-medium">{project.name}</span> cannot be
          undone; only a backup of the whole instance brings it back.
        </p>
        <Button
          variant="destructive"
          className="self-start sm:self-auto"
          onClick={() => setOpen(true)}
        >
          Delete project
        </Button>
      </div>
      <Dialog open={open} onOpenChange={change}>
        <DialogContent>
          <DialogHeader>
            <DialogTitle>Delete {project.name}?</DialogTitle>
            <DialogDescription>
              This removes the project&apos;s database with every table and row,
              its platforms, its database roles and its keys. It cannot be
              undone; only a backup of the whole instance brings it back.
            </DialogDescription>
          </DialogHeader>
          <TypeToConfirm
            resourceName={project.name}
            actionLabel={deleting ? "Deleting…" : "Delete project"}
            onConfirm={() => void confirm()}
          >
            <FormAlert message={message} />
          </TypeToConfirm>
        </DialogContent>
      </Dialog>
    </SettingsSection>
  );
}

function messageFor(error: unknown): FormMessage {
  if (error instanceof OrvanoApiError && error.code === "project.busy") {
    return {
      title: "The project is busy",
      body: "This project is in use right now. Try again in a moment.",
    };
  }
  if (error instanceof OrvanoApiError) {
    return { title: error.detail, body: error.hint };
  }
  if (error instanceof OrvanoNetworkError) {
    return {
      title: "Could not reach Orvano",
      body: "Check that the server is running and your connection works, then try again.",
    };
  }
  return { title: "Something went wrong", body: "Try again." };
}
