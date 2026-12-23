import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useRouter } from "@/router/navigation";
import { useId, useRef, useState } from "react";
import { useForm, useWatch } from "react-hook-form";
import { OrvanoApiError } from "orvano";

import type { Bucket, UpdateBucketRequest } from "@orvano/management";

import {
  applyProblem,
  fieldsOf,
  FormAlert,
  type FormMessage,
} from "@/auth/form-problems";
import { TypeToConfirm } from "@/components/type-to-confirm";
import { Button } from "@/components/ui/button";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { FieldGroup } from "@/components/ui/field";
import { ConfirmDialog } from "@/members/confirm-dialog";
import { usePaletteAction } from "@/palette/intent";

import {
  BucketPage,
  focusBucketHeading,
  type BucketTabProps,
} from "./bucket-page";
import {
  BucketLimitFields,
  bucketField,
  bucketSchema,
  bytesOf,
  typesOf,
  valuesOf,
  type BucketValues,
} from "./bucket-form";
import { bucketKey, bucketsKey, deleteBucket, updateBucket } from "./buckets";
import { browseBucketKey } from "./files/browse";
import { storageHref } from "./routes";
import { formatBytesLong } from "./sizes";

/** The Settings tab (spec 0052, AC-18, AC-19). */
export function SettingsTab() {
  return (
    <BucketPage readOnlyNote="You have read access. Developers and admins change and delete buckets.">
      {(props) => (
        <div className="flex flex-col gap-6">
          {props.canChange ? (
            <SettingsForm key={props.bucket.id} {...props} />
          ) : (
            <ReadOnlySettings bucket={props.bucket} />
          )}
          {props.canChange && <DeleteBucket {...props} />}
        </div>
      )}
    </BucketPage>
  );
}

const nameNote = "A bucket's name never changes.";

function sameTypes(a: readonly string[], b: readonly string[]) {
  return a.length === b.length && a.every((t, i) => t === b[i]);
}

/** Only the fields that differ from the bucket (AC-18). */
function changesOf(bucket: Bucket, values: BucketValues): UpdateBucketRequest {
  const body: UpdateBucketRequest = {};
  const bytes = bytesOf(values);
  if (bytes !== bucket.max_file_size) {
    body.max_file_size = bytes;
  }
  const types = typesOf(values.types);
  if (!sameTypes(types, bucket.allowed_mime_types)) {
    body.allowed_mime_types = types;
  }
  if (values.public !== bucket.public) {
    body.public = values.public;
  }
  return body;
}

function SettingsForm({ project, bucket }: BucketTabProps) {
  const id = useId();
  const client = useQueryClient();
  const [message, setMessage] = useState<FormMessage | null>(null);
  const [status, setStatus] = useState("");
  const [asking, setAsking] = useState<UpdateBucketRequest | null>(null);
  const save = useRef<HTMLButtonElement>(null);
  const form = useForm<BucketValues>({
    resolver: zodResolver(bucketSchema),
    defaultValues: valuesOf(bucket),
  });
  const { isSubmitting } = form.formState;
  const watched = useWatch({ control: form.control }) as BucketValues;
  const pending = bucketSchema.safeParse(watched).success
    ? changesOf(bucket, watched)
    : // While a field is invalid, Save stays on so the person learns what is wrong.
      { invalid: true };
  const dirty = Object.keys(pending).length > 0;
  const closing = bucket.public && watched.public === false;

  const send = async (body: UpdateBucketRequest) => {
    setMessage(null);
    try {
      const next = await updateBucket(project, bucket.name, body);
      client.setQueryData(bucketKey(project, bucket.name), next);
      void client.invalidateQueries({ queryKey: bucketsKey(project) });
      // Thumbnail links depend on the bucket only through access; refetch shown folders anyway after a public change.
      if (body.public !== undefined) {
        void client.invalidateQueries({
          queryKey: browseBucketKey(project, bucket.name),
        });
      }
      // The saved bucket becomes the form's base, so Save turns off and Reset goes back to it.
      form.reset(valuesOf(next));
      setStatus("Settings saved.");
    } catch (error) {
      setMessage(
        applyProblem(form, error, fieldsOf<BucketValues>(error, bucketField)),
      );
    }
  };

  const submit = form.handleSubmit(async (values) => {
    setStatus("");
    const body = changesOf(bucket, values);
    if (Object.keys(body).length === 0) {
      return;
    }
    if (body.public === true) {
      setAsking(body);
      return;
    }
    await send(body);
  });

  return (
    <form noValidate onSubmit={submit} className="flex max-w-xl flex-col gap-4">
      <div className="flex flex-col gap-1">
        <p className="text-small font-medium text-ink">Name</p>
        <p className="font-mono text-mono text-ink">{bucket.name}</p>
        <p className="text-small text-ink-muted">{nameNote}</p>
      </div>
      <FieldGroup>
        <BucketLimitFields id={id} form={form} disabled={isSubmitting} />
      </FieldGroup>
      {closing && (
        <p className="rounded-md border border-border bg-surface-subtle px-3 py-2 text-small text-ink">
          When you save, plain links to this bucket&apos;s files stop working.
          Signed links keep working until they expire.
        </p>
      )}
      <FormAlert message={message} />
      <p role="status" className="text-small text-ink empty:hidden">
        {status}
      </p>
      <div className="flex gap-2">
        <Button ref={save} type="submit" disabled={isSubmitting || !dirty}>
          {isSubmitting && (
            <Loader2 aria-hidden="true" className="animate-spin" />
          )}
          Save
        </Button>
        <Button
          type="button"
          variant="secondary"
          disabled={isSubmitting || !dirty}
          onClick={() => {
            form.reset(valuesOf(bucket));
            setMessage(null);
          }}
        >
          Reset
        </Button>
      </div>
      <ConfirmDialog
        open={asking !== null}
        onOpenChange={(next) => !next && setAsking(null)}
        title={`Make ${bucket.name} public?`}
        description="Anyone with a plain link can download every file in it, now and later."
        action="Make public"
        onConfirm={async () => {
          if (asking) {
            await send(asking);
          }
        }}
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          save.current?.focus();
        }}
      />
    </form>
  );
}

/** A viewer's view of the settings (AC-18, AC-21). */
function ReadOnlySettings({ bucket }: { bucket: Bucket }) {
  return (
    <dl className="grid max-w-xl grid-cols-[auto_1fr] gap-x-6 gap-y-3 text-sm">
      <dt className="text-ink-muted">Name</dt>
      <dd className="text-ink">
        <span className="font-mono">{bucket.name}</span>
        <span className="block text-small text-ink-muted">{nameNote}</span>
      </dd>
      <dt className="text-ink-muted">Max file size</dt>
      <dd className="text-ink">{formatBytesLong(bucket.max_file_size)}</dd>
      <dt className="text-ink-muted">Allowed types</dt>
      <dd className="font-mono text-ink">
        {bucket.allowed_mime_types.length > 0
          ? bucket.allowed_mime_types.join(", ")
          : "Any type"}
      </dd>
      <dt className="text-ink-muted">Public</dt>
      <dd className="text-ink">
        {bucket.public
          ? "Yes: anyone with a plain link can download every file"
          : "No"}
      </dd>
    </dl>
  );
}

/** Delete bucket (AC-19): typing the name enables Delete; afterwards the bucket list opens. */
function DeleteBucket({ project, bucket }: BucketTabProps) {
  const id = useId();
  const router = useRouter();
  const client = useQueryClient();
  const [open, setOpen] = useState(false);
  const [deleting, setDeleting] = useState(false);
  const [message, setMessage] = useState<FormMessage | null>(null);
  const opener = useRef<HTMLButtonElement>(null);
  const [left, setLeft] = useState(false);
  // The command palette's Delete bucket opens this same typed confirm (spec 0088).
  usePaletteAction("storage.delete_bucket", () => setOpen(true), {
    enabled: true,
    target: bucket.name,
  });

  const confirm = async () => {
    setMessage(null);
    setDeleting(true);
    try {
      await deleteBucket(project, bucket.name);
    } catch (error) {
      // Deleted by someone else meanwhile counts as deleted.
      if (!(
        error instanceof OrvanoApiError &&
        error.code === "storage.bucket_not_found"
      )) {
        setDeleting(false);
        setMessage(
          error instanceof OrvanoApiError
            ? { title: error.detail, body: error.hint }
            : {
                title: "Could not reach Orvano",
                body: "Check your connection, then try again.",
              },
        );
        return;
      }
    }
    setLeft(true);
    setOpen(false);
    client.removeQueries({ queryKey: bucketKey(project, bucket.name) });
    client.removeQueries({ queryKey: browseBucketKey(project, bucket.name) });
    await client.invalidateQueries({ queryKey: bucketsKey(project) });
    router.push(storageHref(project));
  };

  return (
    <section
      aria-labelledby={`${id}-title`}
      className="flex max-w-xl flex-col gap-3 rounded-md border border-danger p-4"
    >
      <h2 id={`${id}-title`} className="text-body-strong text-ink">
        Delete bucket
      </h2>
      <p className="text-small text-ink-muted">
        Deletes the bucket and every file in it. Signed and plain links to its
        files stop working.
      </p>
      <Button
        ref={opener}
        variant="destructive"
        className="self-start"
        onClick={() => setOpen(true)}
      >
        Delete bucket
      </Button>
      <Dialog open={open} onOpenChange={(next) => !deleting && setOpen(next)}>
        <DialogContent
          onCloseAutoFocus={(event) => {
            event.preventDefault();
            if (!left) {
              if (opener.current) {
                opener.current.focus();
              } else {
                focusBucketHeading();
              }
            }
          }}
        >
          <DialogHeader>
            <DialogTitle>Delete {bucket.name}?</DialogTitle>
            <DialogDescription>
              Every file in it is deleted, and links to them stop working. This
              cannot be undone.
            </DialogDescription>
          </DialogHeader>
          <TypeToConfirm
            resourceName={bucket.name}
            actionLabel={deleting ? "Deleting…" : "Delete"}
            onConfirm={() => void confirm()}
          >
            <FormAlert message={message} />
          </TypeToConfirm>
        </DialogContent>
      </Dialog>
    </section>
  );
}
