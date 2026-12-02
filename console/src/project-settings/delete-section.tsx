"use client";

import { useQueryClient } from "@tanstack/react-query";
import { useRouter } from "next/navigation";
import { useId, useState } from "react";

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
import { ApiProblem, ApiUnreachable } from "@/lib/api/client";
import type { ProjectBody } from "@/lib/api/types";
import { deleteProject, projectKey, projectsKey } from "@/projects/projects";

import { platformsKey } from "./platforms";
import { SettingsSection } from "./settings-section";

/**
 * Delete project (spec 0012, AC-17), for an admin only: a dialog that says what goes and that it cannot be undone,
 * and enables "Delete project" only while the typed text equals the project's name exactly.
 */
export function DeleteSection({ project }: { project: ProjectBody }) {
  const id = useId();
  const router = useRouter();
  const client = useQueryClient();
  const [open, setOpen] = useState(false);
  const [deleting, setDeleting] = useState(false);
  const [message, setMessage] = useState<FormMessage | null>(null);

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
      actions={
        <Button variant="destructive" onClick={() => setOpen(true)}>
          Delete project
        </Button>
      }
    >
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
  if (error instanceof ApiProblem && error.code === "project.busy") {
    return {
      title: "The project is busy",
      body: "This project is in use right now. Try again in a moment.",
    };
  }
  if (error instanceof ApiProblem) {
    return { title: error.detail, body: error.hint };
  }
  if (error instanceof ApiUnreachable) {
    return {
      title: "Could not reach Orvano",
      body: "Check that the server is running and your connection works, then try again.",
    };
  }
  return { title: "Something went wrong", body: "Try again." };
}
