import { useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { OrvanoApiError } from "orvano";
import { useId, useState } from "react";

import type { GitHubInstallation, SiteGitHubLink } from "@orvano/management";

import { Button } from "@/components/ui/button";
import {
  Field,
  FieldDescription,
  FieldError,
  FieldLabel,
} from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import { ProblemAlert } from "@/functions/problem-alert";
import { isStale } from "@/functions/problems";
import { installationOf } from "@/github/github";
import { InstallationPicker, RepositoryPicker } from "@/github/pickers";

import { setSiteLink, siteLinkKey } from "../sites";

type Errors = {
  repository?: string;
  production_branch?: string;
  folder?: string;
};

/** The codes and fields the server answers for one field of the form. */
const fieldOf: Record<string, keyof Errors> = {
  "github.repository_not_found": "repository",
  "github.branch_not_found": "production_branch",
  repository: "repository",
  production_branch: "production_branch",
  folder: "folder",
};

/** The previews choices in words (spec 0090, AC-10). */
export const previewWords: Readonly<Record<string, string>> = {
  all: "All branches",
  pull_requests: "Only pull requests",
  none: "None",
};

/**
 * The site link form (spec 0090, AC-10): the shared installation and repository pickers (`src/github/`), the
 * production branch prefilled with the repository's default branch, the folder and the previews choice. On Change it
 * starts from the current link.
 */
export function SiteLinkForm({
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
  current: SiteGitHubLink | null;
  onDone: (text: string) => void;
  onCancel?: () => void;
}) {
  const id = useId();
  const client = useQueryClient();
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
  const [branch, setBranch] = useState(current?.production_branch ?? "");
  const [folder, setFolder] = useState(current?.folder ?? "");
  const [previews, setPreviews] = useState(current?.previews ?? "");
  const [errors, setErrors] = useState<Errors>({});
  const [error, setError] = useState<unknown>(null);
  const [saving, setSaving] = useState(false);

  const submit = async () => {
    const found: Errors = {};
    if (!repository) {
      found.repository = "Pick a repository.";
    }
    if (!branch.trim()) {
      found.production_branch = "Enter the branch that deploys to production.";
    }
    setErrors(found);
    setError(null);
    if (Object.keys(found).length > 0) {
      return;
    }
    setSaving(true);
    try {
      await setSiteLink(project, name, {
        repository,
        production_branch: branch.trim(),
        folder: folder.trim() || null,
        ...(previews ? { previews } : {}),
      });
      await client.invalidateQueries({ queryKey: siteLinkKey(project, name) });
      onDone(
        `${name} is linked to ${repository}. A push to ${branch.trim()} deploys production.`,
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
        void client.invalidateQueries({
          queryKey: siteLinkKey(project, name),
        });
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
      <Field data-invalid={errors.production_branch ? true : undefined}>
        <FieldLabel htmlFor={`${id}-branch`}>Production branch</FieldLabel>
        <Input
          id={`${id}-branch`}
          value={branch}
          disabled={saving}
          autoComplete="off"
          spellCheck={false}
          className="font-mono"
          aria-invalid={errors.production_branch ? true : undefined}
          aria-describedby={`${id}-branch-error`}
          onChange={(event) => setBranch(event.target.value)}
        />
        <FieldError id={`${id}-branch-error`}>
          {errors.production_branch}
        </FieldError>
      </Field>
      <Field data-invalid={errors.folder ? true : undefined}>
        <FieldLabel htmlFor={`${id}-folder`}>Folder (optional)</FieldLabel>
        <Input
          id={`${id}-folder`}
          value={folder}
          disabled={saving}
          autoComplete="off"
          spellCheck={false}
          placeholder="apps/web"
          className="font-mono"
          aria-invalid={errors.folder ? true : undefined}
          aria-describedby={`${id}-folder-help ${id}-folder-error`}
          onChange={(event) => setFolder(event.target.value)}
        />
        <FieldDescription id={`${id}-folder-help`}>
          The site&apos;s folder in the repository. Leave it empty for the
          repository root.
        </FieldDescription>
        <FieldError id={`${id}-folder-error`}>{errors.folder}</FieldError>
      </Field>
      <Field>
        <FieldLabel htmlFor={`${id}-previews`}>Previews</FieldLabel>
        <Select value={previews} onValueChange={setPreviews} disabled={saving}>
          <SelectTrigger
            id={`${id}-previews`}
            className="w-full"
            aria-describedby={`${id}-previews-help`}
          >
            <SelectValue placeholder="The instance's default" />
          </SelectTrigger>
          <SelectContent>
            {Object.entries(previewWords).map(([value, label]) => (
              <SelectItem key={value} value={value}>
                {label}
              </SelectItem>
            ))}
          </SelectContent>
        </Select>
        <FieldDescription id={`${id}-previews-help`}>
          Which other branches deploy as previews, each at its own address.
        </FieldDescription>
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
