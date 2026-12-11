"use client";

import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useRouter } from "next/navigation";
import { useId, useState, type RefObject } from "react";
import { useForm } from "react-hook-form";
import { OrvanoApiError } from "orvano";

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
import { storageNav } from "@/shell/nav";

import {
  BucketLimitFields,
  bucketField,
  bucketSchema,
  bytesOf,
  newBucketValues,
  typesOf,
  type BucketValues,
} from "./bucket-form";
import { bucketsKey, createBucket } from "./buckets";
import { bucketHref } from "./routes";

/**
 * New bucket (spec 0052, AC-8): the name, the size limit, the allowed types and Public. It creates the bucket without
 * rules and says so; on success the new bucket's Files tab opens.
 */
export function NewBucketDialog({
  project,
  open,
  onOpenChange,
  opener,
}: {
  project: string;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  opener: RefObject<HTMLElement | null>;
}) {
  const id = useId();
  const client = useQueryClient();
  const router = useRouter();
  const [navigated, setNavigated] = useState(false);
  const [message, setMessage] = useState<FormMessage | null>(null);
  const form = useForm<BucketValues>({
    resolver: zodResolver(bucketSchema),
    defaultValues: newBucketValues,
  });
  const { errors, isSubmitting } = form.formState;

  const change = (next: boolean) => {
    if (!next && isSubmitting) {
      return;
    }
    if (!next) {
      form.reset(newBucketValues);
      setMessage(null);
    }
    onOpenChange(next);
  };

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    try {
      const bucket = await createBucket(project, {
        name: values.name,
        max_file_size: bytesOf(values),
        allowed_mime_types: typesOf(values.types),
        public: values.public,
      });
      await client.invalidateQueries({ queryKey: bucketsKey(project) });
      form.reset(newBucketValues);
      setNavigated(true);
      onOpenChange(false);
      router.push(bucketHref(storageNav.files.route, project, bucket.name));
    } catch (error) {
      if (
        error instanceof OrvanoApiError &&
        error.code === "storage.bucket_exists"
      ) {
        form.setError("name", {
          type: "server",
          message: "This project already has a bucket with this name.",
        });
        form.setFocus("name");
        return;
      }
      setMessage(
        applyProblem(form, error, fieldsOf<BucketValues>(error, bucketField)),
      );
    }
  });

  return (
    <Dialog open={open} onOpenChange={change}>
      <DialogContent
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          if (navigated) {
            setNavigated(false);
            return;
          }
          opener.current?.focus();
        }}
      >
        <DialogHeader>
          <DialogTitle>New bucket</DialogTitle>
          <DialogDescription>
            A bucket holds files with one size limit, one list of types and one
            set of rules.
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
                text: "Lowercase letters, digits, _ and -. It never changes.",
              }}
            >
              <Input
                id={`${id}-name`}
                aria-invalid={errors.name ? true : undefined}
                aria-describedby={`${id}-name-help ${id}-name-error`}
                aria-required="true"
                autoComplete="off"
                spellCheck={false}
                placeholder="avatars"
                className="font-mono"
                {...form.register("name")}
              />
            </TextField>
            <BucketLimitFields id={id} form={form} disabled={isSubmitting} />
          </FieldGroup>
          <p className="text-small text-ink-muted">
            App users and guests get no access until you add rules.
          </p>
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
              Create bucket
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}
