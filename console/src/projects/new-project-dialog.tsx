import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useRouter } from "@/router/navigation";
import { useId, useState, type RefObject } from "react";
import { useForm } from "react-hook-form";
import { z } from "zod";
import { OrvanoApiError } from "orvano";

import {
  applyProblem,
  FormAlert,
  type FormMessage,
} from "@/auth/form-problems";
import { TextField } from "@/auth/text-field";
import { Button } from "@/components/ui/button";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { FieldGroup } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { pages } from "@/router/pages";
import { projectHref } from "@/shell/project-id";

import { createProject, nameSchema, projectKey, projectsKey } from "./projects";

const schema = z.object({ name: nameSchema });

type Values = z.infer<typeof schema>;

/**
 * "New project" (spec 0012, "Projects page"): one name. On `201` it closes, caches the new project, refreshes the
 * list and opens the project's Database page (spec 0074, AC-19). A taken name and field errors show on the field.
 */
export function NewProjectDialog({
  open,
  onOpenChange,
  opener,
}: {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  /** Opened from state, not a trigger: closing without creating returns focus here (WCAG 2.4.3). */
  opener?: RefObject<HTMLElement | null>;
}) {
  const id = useId();
  const [created, setCreated] = useState(false);
  const router = useRouter();
  const client = useQueryClient();
  const [message, setMessage] = useState<FormMessage | null>(null);
  const form = useForm<Values>({
    resolver: zodResolver(schema),
    defaultValues: { name: "" },
  });
  const { errors, isSubmitting } = form.formState;

  const change = (next: boolean) => {
    if (!next && isSubmitting) {
      return;
    }
    if (!next) {
      form.reset();
      setMessage(null);
    }
    onOpenChange(next);
  };

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    try {
      const project = await createProject(values.name);
      client.setQueryData(projectKey(project.id), project);
      void client.invalidateQueries({ queryKey: projectsKey });
      form.reset();
      setCreated(true);
      onOpenChange(false);
      router.push(projectHref(pages.database.path, project.id));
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
    <Dialog open={open} onOpenChange={change}>
      <DialogContent
        onCloseAutoFocus={(event) => {
          // After a create the new page's heading takes focus (spec 0074, AC-6).
          if (created) {
            event.preventDefault();
            setCreated(false);
          } else if (opener?.current) {
            event.preventDefault();
            opener.current.focus();
          }
        }}
      >
        <DialogHeader>
          <DialogTitle>New project</DialogTitle>
          <DialogDescription>
            A project is one app&apos;s backend, with its own database. Make
            separate projects for dev and production.
          </DialogDescription>
        </DialogHeader>
        <form noValidate onSubmit={submit} className="flex flex-col gap-4">
          <FieldGroup>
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
                {...form.register("name")}
              />
            </TextField>
          </FieldGroup>
          <FormAlert message={message} />
          <DialogFooter>
            <Button
              type="button"
              variant="secondary"
              onClick={() => change(false)}
              disabled={isSubmitting}
            >
              Cancel
            </Button>
            <Button type="submit" disabled={isSubmitting}>
              {isSubmitting && (
                <Loader2 aria-hidden="true" className="animate-spin" />
              )}
              Create project
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}
