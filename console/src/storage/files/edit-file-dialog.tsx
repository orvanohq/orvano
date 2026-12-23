import { announce } from "@/palette/store";
import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useId, useState } from "react";
import { useForm } from "react-hook-form";
import { z } from "zod";

import type {
  FileMetadata,
  StoredFile,
  UpdateFileRequest,
  UserId,
} from "@orvano/management";

import {
  applyProblem,
  fieldsOf,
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
import { Textarea } from "@/components/ui/textarea";
import { userIdPattern } from "@/users/users";

import { browseBucketKey } from "./browse";
import { fileKey, updateFile } from "./files";

/** Metadata holds at most 8 KiB of JSON (spec 0041). */
const maxMetadataBytes = 8 * 1024;

const schema = z
  .object({
    name: z.string(),
    owner: z.string().trim(),
    metadata: z.string(),
  })
  .superRefine((values, ctx) => {
    if (
      values.name.length === 0 ||
      new TextEncoder().encode(values.name).length > 1024
    ) {
      ctx.addIssue({
        code: "custom",
        path: ["name"],
        message: "Enter a name of 1 to 1,024 bytes.",
      });
    }
    if (values.owner !== "" && !userIdPattern.test(values.owner)) {
      ctx.addIssue({
        code: "custom",
        path: ["owner"],
        message:
          "Use a user ID (usr_ and 26 more letters and digits), or leave it empty for no owner.",
      });
    }
    let parsed: unknown;
    try {
      parsed = JSON.parse(values.metadata);
    } catch {
      ctx.addIssue({
        code: "custom",
        path: ["metadata"],
        message: "Enter valid JSON.",
      });
      return;
    }
    if (
      typeof parsed !== "object" ||
      parsed === null ||
      Array.isArray(parsed)
    ) {
      ctx.addIssue({
        code: "custom",
        path: ["metadata"],
        message: "Metadata is a JSON object, such as {}.",
      });
    } else if (
      new TextEncoder().encode(JSON.stringify(parsed)).length > maxMetadataBytes
    ) {
      ctx.addIssue({
        code: "custom",
        path: ["metadata"],
        message: "Metadata holds at most 8 KiB of JSON.",
      });
    }
  });

type Values = z.infer<typeof schema>;

function valuesOf(file: StoredFile): Values {
  return {
    name: file.name,
    owner: file.owner_id ?? "",
    metadata: JSON.stringify(file.metadata, null, 2),
  };
}

function fieldOf(field: string): keyof Values | undefined {
  const base = field.split(/[.[]/)[0];
  return base === "name"
    ? "name"
    : base === "owner_id"
      ? "owner"
      : base === "metadata"
        ? "metadata"
        : undefined;
}

/** Only the fields that changed (AC-13). Metadata compares as JSON, so a reformat alone is no change. */
function changesOf(file: StoredFile, values: Values): UpdateFileRequest {
  const body: UpdateFileRequest = {};
  if (values.name !== file.name) {
    body.name = values.name;
  }
  const owner = values.owner === "" ? null : (values.owner as UserId);
  if (owner !== file.owner_id) {
    body.owner_id = owner;
  }
  const metadata = JSON.parse(values.metadata) as FileMetadata;
  if (JSON.stringify(metadata) !== JSON.stringify(file.metadata)) {
    body.metadata = metadata;
  }
  return body;
}

/** Edit a file's name, owner and metadata (spec 0052, AC-13). */
export function EditFileDialog({
  project,
  bucket,
  file,
  open,
  onOpenChange,
  onCloseAutoFocus,
}: {
  project: string;
  bucket: string;
  file: StoredFile;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  onCloseAutoFocus?: (event: Event) => void;
}) {
  const id = useId();
  const client = useQueryClient();
  const [message, setMessage] = useState<FormMessage | null>(null);
  const form = useForm<Values>({
    resolver: zodResolver(schema),
    values: valuesOf(file),
  });
  const { errors, isSubmitting } = form.formState;

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    const body = changesOf(file, values);
    if (Object.keys(body).length === 0) {
      onOpenChange(false);
      return;
    }
    try {
      const next = await updateFile(project, bucket, file.id, body);
      client.setQueryData(fileKey(project, bucket, file.id), next);
      void client.invalidateQueries({
        queryKey: browseBucketKey(project, bucket),
      });
      onOpenChange(false);
      announce("File saved.");
    } catch (error) {
      setMessage(applyProblem(form, error, fieldsOf<Values>(error, fieldOf)));
    }
  });

  return (
    <Dialog
      open={open}
      onOpenChange={(next) => {
        if (isSubmitting) {
          return;
        }
        if (!next) {
          form.reset(valuesOf(file));
          setMessage(null);
        }
        onOpenChange(next);
      }}
    >
      <DialogContent onCloseAutoFocus={onCloseAutoFocus}>
        <DialogHeader>
          <DialogTitle>Edit file</DialogTitle>
          <DialogDescription>
            Change the name, the owner or the metadata. The bytes stay; use
            Replace for those.
          </DialogDescription>
        </DialogHeader>
        <form noValidate onSubmit={submit} className="flex flex-col gap-4">
          <FieldGroup>
            <TextField
              label="Name"
              error={errors.name}
              errorId={`${id}-name-error`}
              help={{
                id: `${id}-name-help`,
                text: "A / in the name puts the file in a folder.",
              }}
            >
              <Input
                id={`${id}-name`}
                autoComplete="off"
                spellCheck={false}
                className="font-mono"
                aria-invalid={errors.name ? true : undefined}
                aria-describedby={`${id}-name-help ${id}-name-error`}
                {...form.register("name")}
              />
            </TextField>
            <TextField
              label="Owner ID"
              error={errors.owner}
              errorId={`${id}-owner-error`}
              help={{
                id: `${id}-owner-help`,
                text: "An app user's ID. Leave it empty for no owner.",
              }}
            >
              <Input
                id={`${id}-owner`}
                autoComplete="off"
                spellCheck={false}
                placeholder="usr_…"
                className="font-mono"
                aria-invalid={errors.owner ? true : undefined}
                aria-describedby={`${id}-owner-help ${id}-owner-error`}
                {...form.register("owner")}
              />
            </TextField>
            <TextField
              label="Metadata"
              error={errors.metadata}
              errorId={`${id}-metadata-error`}
              help={{
                id: `${id}-metadata-help`,
                text: "A JSON object of at most 8 KiB.",
              }}
            >
              <Textarea
                id={`${id}-metadata`}
                rows={6}
                spellCheck={false}
                className="font-mono text-mono-small"
                aria-invalid={errors.metadata ? true : undefined}
                aria-describedby={`${id}-metadata-help ${id}-metadata-error`}
                {...form.register("metadata")}
              />
            </TextField>
          </FieldGroup>
          <FormAlert message={message} />
          <DialogFooter>
            <Button
              type="button"
              variant="secondary"
              disabled={isSubmitting}
              onClick={() => onOpenChange(false)}
            >
              Cancel
            </Button>
            <Button type="submit" disabled={isSubmitting}>
              {isSubmitting && (
                <Loader2 aria-hidden="true" className="animate-spin" />
              )}
              Save
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}
