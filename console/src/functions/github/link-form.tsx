import { useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useId, useState } from "react";
import { OrvanoApiError } from "orvano";

import type {
  FunctionGitHubLink,
  GitHubInstallation,
} from "@orvano/management";

import { Button } from "@/components/ui/button";
import {
  Field,
  FieldDescription,
  FieldError,
  FieldLabel,
} from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { installationOf } from "@/github/github";
import { InstallationPicker, RepositoryPicker } from "@/github/pickers";

import { ProblemAlert } from "../problem-alert";
import { isStale } from "../problems";
import { linkKey, setLink } from "./github-link";

type Errors = { repository?: string; branch?: string; folder?: string };

/** The codes and fields the server answers for one field of the form. */
const fieldOf: Record<string, keyof Errors> = {
  "github.repository_not_found": "repository",
  "github.branch_not_found": "branch",
  repository: "repository",
  branch: "branch",
  folder: "folder",
};

/**
 * The link form (spec 0068, AC-14): installation, a searchable repository list with Load more, branch prefilled with
 * the repository's default branch, and folder. On Change it starts from the current link.
 */
export function LinkForm({
  project,
  name,
  installations,
  current,
  onDone,
  onCancel,
}: {
  project: string;
  name: string;
  installations: readonly GitHubInstallation[];
  current: FunctionGitHubLink | null;
  onDone: (text: string) => void;
  onCancel?: () => void;
}) {
  const id = useId();
  const client = useQueryClient();
  // On Change: the installation whose account owns the linked repository, and that repository (AC-14).
  const owner = current
    ? installationOf(installations, current.repository)
    : null;
  const [installation, setInstallation] = useState<number | null>(
    () =>
      owner?.id ??
      (!current && installations.length === 1 ? installations[0].id : null),
  );
  const [repository, setRepository] = useState(
    owner && current ? current.repository : "",
  );
  const [branch, setBranch] = useState(current?.branch ?? "");
  const [folder, setFolder] = useState(current?.folder ?? "");
  const [errors, setErrors] = useState<Errors>({});
  const [error, setError] = useState<unknown>(null);
  const [saving, setSaving] = useState(false);

  const submit = async () => {
    const found: Errors = {};
    if (!repository) {
      found.repository = "Pick a repository.";
    }
    if (!branch.trim()) {
      found.branch = "Enter the branch to deploy.";
    }
    setErrors(found);
    setError(null);
    if (Object.keys(found).length > 0) {
      return;
    }
    setSaving(true);
    try {
      await setLink(project, name, {
        repository,
        branch: branch.trim(),
        folder: folder.trim() || null,
      });
      await client.invalidateQueries({ queryKey: linkKey(project, name) });
      onDone(
        `${name} is linked to ${repository} on ${branch.trim()}. A push there deploys it.`,
      );
    } catch (failure) {
      if (failure instanceof OrvanoApiError) {
        const byCode = fieldOf[failure.code];
        if (byCode) {
          setErrors({ [byCode]: failure.detail });
          return;
        }
        const named = failure.errors.filter((e) => fieldOf[e.field]);
        if (
          failure.code === "request.validation_failed" &&
          named.length > 0 &&
          named.length === failure.errors.length
        ) {
          setErrors(
            Object.fromEntries(named.map((e) => [fieldOf[e.field], e.detail])),
          );
          return;
        }
      }
      setError(failure);
      if (isStale(failure)) {
        void client.invalidateQueries({ queryKey: linkKey(project, name) });
      }
    } finally {
      setSaving(false);
    }
  };

  return (
    <form
      noValidate
      aria-labelledby={`${id}-title`}
      className="flex max-w-2xl flex-col gap-4 rounded-lg border border-border p-4"
      onSubmit={(event) => {
        event.preventDefault();
        void submit();
      }}
    >
      <h2 id={`${id}-title`} className="text-h2 text-ink">
        {current ? "Change the link" : "Link a repository"}
      </h2>
      <InstallationPicker
        id={id}
        installations={installations}
        value={installation}
        onChange={(next) => {
          setInstallation(next);
          setRepository("");
        }}
        disabled={saving}
      />
      <RepositoryPicker
        id={id}
        installation={installation}
        value={repository}
        onChange={(r) => {
          setRepository(r.full_name);
          setBranch(r.default_branch);
        }}
        error={errors.repository}
        disabled={saving}
      />
      <Field data-invalid={errors.branch ? true : undefined}>
        <FieldLabel htmlFor={`${id}-branch`}>Branch</FieldLabel>
        <Input
          id={`${id}-branch`}
          value={branch}
          disabled={saving}
          autoComplete="off"
          spellCheck={false}
          className="font-mono"
          aria-invalid={errors.branch ? true : undefined}
          aria-describedby={`${id}-branch-error`}
          onChange={(event) => setBranch(event.target.value)}
        />
        <FieldError id={`${id}-branch-error`}>{errors.branch}</FieldError>
      </Field>
      <Field data-invalid={errors.folder ? true : undefined}>
        <FieldLabel htmlFor={`${id}-folder`}>Folder (optional)</FieldLabel>
        <Input
          id={`${id}-folder`}
          value={folder}
          disabled={saving}
          autoComplete="off"
          spellCheck={false}
          placeholder="functions/hello"
          className="font-mono"
          aria-invalid={errors.folder ? true : undefined}
          aria-describedby={`${id}-folder-help ${id}-folder-error`}
          onChange={(event) => setFolder(event.target.value)}
        />
        <FieldDescription id={`${id}-folder-help`}>
          The function&apos;s folder in the repository. Leave it empty for the
          repository root.
        </FieldDescription>
        <FieldError id={`${id}-folder-error`}>{errors.folder}</FieldError>
      </Field>
      <ProblemAlert error={error} />
      <div className="flex gap-2">
        <Button type="submit" disabled={saving}>
          {saving && <Loader2 aria-hidden="true" className="animate-spin" />}
          {current ? "Save link" : "Link"}
        </Button>
        {onCancel && (
          <Button
            type="button"
            variant="secondary"
            disabled={saving}
            onClick={onCancel}
          >
            Cancel
          </Button>
        )}
      </div>
    </form>
  );
}
