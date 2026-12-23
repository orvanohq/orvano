import { ReadOnlyNote } from "@/components/read-only-note";
import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useEffect, useId, useState } from "react";
import { useForm } from "react-hook-form";
import { z } from "zod";
import { OrvanoApiError } from "orvano";
import type { Project } from "@orvano/management";

import {
  applyProblem,
  FormAlert,
  type FormMessage,
} from "@/auth/form-problems";
import { hasRole, useRole } from "@/auth/roles";
import { TextField } from "@/auth/text-field";
import { CopyButton } from "@/components/copy-button";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import {
  nameSchema,
  projectKey,
  projectsKey,
  renameProject,
} from "@/projects/projects";

import { SettingsSection } from "./settings-section";
import { When } from "@/components/when";
import { usePaletteAction } from "@/palette/intent";

const schema = z.object({ name: nameSchema });

type Values = z.infer<typeof schema>;

/**
 * General (spec 0012, AC-17): the name, which a developer or admin can rename, the ID with a copy button and the
 * created date. A saved rename updates the cached project, so the top bar and the cards follow.
 */
export function GeneralSection({ project }: { project: Project }) {
  const id = useId();
  const canRename = hasRole(useRole(), "developer");
  const client = useQueryClient();
  const [message, setMessage] = useState<FormMessage | null>(null);
  const [saved, setSaved] = useState(false);
  const form = useForm<Values>({
    resolver: zodResolver(schema),
    defaultValues: { name: project.name },
  });
  const { errors, isSubmitting, isDirty } = form.formState;
  // The command palette's Rename project puts you in the name field with its text selected (spec 0088).
  usePaletteAction(
    "settings.rename_project",
    () => form.setFocus("name", { shouldSelect: true }),
    { enabled: canRename },
  );

  useEffect(() => {
    if (!form.formState.isDirty) {
      form.reset({ name: project.name });
    }
  }, [project.name, form]);

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    setSaved(false);
    try {
      const renamed = await renameProject(project.id, values.name);
      client.setQueryData(projectKey(project.id), renamed);
      void client.invalidateQueries({ queryKey: projectsKey });
      form.reset({ name: renamed.name });
      setSaved(true);
    } catch (error) {
      if (
        error instanceof OrvanoApiError &&
        error.code === "project.name_taken"
      ) {
        form.setError("name", {
          type: "server",
          message:
            "A project already has this name. Names are compared ignoring case.",
        });
        form.setFocus("name");
        return;
      }
      setMessage(applyProblem(form, error, { name: "name" }));
    }
  });

  return (
    <SettingsSection
      id={`${id}-title`}
      title="General"
      description="The project's name and ID."
    >
      {canRename ? (
        <form
          noValidate
          onSubmit={submit}
          className="flex max-w-xl flex-col gap-3"
        >
          <TextField
            label="Name"
            error={errors.name}
            errorId={`${id}-name-error`}
          >
            <Input
              id={`${id}-name`}
              aria-invalid={errors.name ? true : undefined}
              aria-describedby={`${id}-name-error`}
              aria-required="true"
              autoComplete="off"
              {...form.register("name", { onChange: () => setSaved(false) })}
            />
          </TextField>
          <FormAlert message={message} />
          <div className="flex items-center gap-3">
            <Button type="submit" disabled={isSubmitting || !isDirty}>
              {isSubmitting && (
                <Loader2 aria-hidden="true" className="animate-spin" />
              )}
              Save
            </Button>
            <span role="status" className="text-small text-ink-muted">
              {saved ? "Saved." : ""}
            </span>
          </div>
        </form>
      ) : (
        <ReadOnlyNote text="You have read access. Developers and admins rename the project, and only admins delete it." />
      )}
      <dl className="grid max-w-xl grid-cols-[max-content_minmax(0,1fr)] items-center gap-x-6 gap-y-2 text-body">
        {!canRename && (
          <>
            <dt className="text-ink-muted">Name</dt>
            <dd className="text-ink">{project.name}</dd>
          </>
        )}
        <dt className="text-ink-muted">Project ID</dt>
        <dd className="flex min-w-0 items-center gap-1">
          <span className="truncate font-mono text-mono-small text-ink">
            {project.id}
          </span>
          <CopyButton value={project.id} label="Copy project ID" />
        </dd>
        <dt className="text-ink-muted">Created</dt>
        <dd className="text-ink">
          <When value={project.created_at} />
        </dd>
      </dl>
    </SettingsSection>
  );
}
