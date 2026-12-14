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
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import { LoadError } from "@/components/states/load-error";

import { loaded } from "../functions";
import { ProblemAlert } from "../problem-alert";
import { isStale } from "../problems";
import {
  installationOf,
  linkKey,
  setLink,
  useRepositories,
} from "./github-link";
import { Loading } from "@/components/states/loading";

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
  const [search, setSearch] = useState("");
  const [errors, setErrors] = useState<Errors>({});
  const [error, setError] = useState<unknown>(null);
  const [saving, setSaving] = useState(false);
  const repos = useRepositories(installation);
  const list = loaded(repos.data?.pages);
  const shown = list.filter((r) =>
    r.full_name.toLowerCase().includes(search.trim().toLowerCase()),
  );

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
      <Field>
        <FieldLabel htmlFor={`${id}-installation`}>GitHub account</FieldLabel>
        <Select
          value={installation === null ? "" : String(installation)}
          onValueChange={(value) => {
            setInstallation(Number(value));
            setRepository("");
            setSearch("");
          }}
          disabled={saving}
        >
          <SelectTrigger id={`${id}-installation`} className="w-full">
            <SelectValue placeholder="Pick the account the App is installed on" />
          </SelectTrigger>
          <SelectContent>
            {installations.map((i) => (
              <SelectItem key={i.id} value={String(i.id)}>
                {i.account}
              </SelectItem>
            ))}
          </SelectContent>
        </Select>
      </Field>
      <fieldset
        className="flex flex-col gap-2"
        aria-describedby={`${id}-repository-error`}
        aria-invalid={errors.repository ? true : undefined}
        disabled={installation === null || saving}
      >
        <legend className="mb-1 text-small font-medium text-ink">
          Repository
        </legend>
        {installation === null ? (
          <p className="text-small text-ink-muted">
            Pick an account to see its repositories.
          </p>
        ) : repos.isPending ? (
          <Loading thing="the repositories" />
        ) : repos.isError ? (
          <LoadError error={repos.error} retry={() => void repos.refetch()} />
        ) : (
          <>
            <Field>
              <FieldLabel htmlFor={`${id}-search`} className="sr-only">
                Search the repositories
              </FieldLabel>
              <Input
                id={`${id}-search`}
                type="search"
                placeholder="Search the loaded repositories"
                value={search}
                autoComplete="off"
                onChange={(event) => setSearch(event.target.value)}
              />
            </Field>
            <div
              role="radiogroup"
              aria-label="Repositories"
              className="flex max-h-56 flex-col gap-1 overflow-y-auto rounded-md border border-border p-2"
            >
              {shown.length === 0 ? (
                <p className="p-1 text-small text-ink-muted">
                  {list.length === 0
                    ? "The App can see no repository of this account."
                    : "No loaded repository matches."}
                </p>
              ) : (
                shown.map((r) => (
                  <label
                    key={r.id}
                    className="flex items-center gap-2 rounded-sm p-1 text-small text-ink has-[:focus-visible]:ring-2 has-[:focus-visible]:ring-ring"
                  >
                    <input
                      type="radio"
                      name={`${id}-repository`}
                      value={r.full_name}
                      checked={repository === r.full_name}
                      className="accent-primary"
                      onChange={() => {
                        setRepository(r.full_name);
                        setBranch(r.default_branch);
                      }}
                    />
                    <span className="font-mono text-mono-small">
                      {r.full_name}
                    </span>
                    {r.private && (
                      <span className="text-ink-muted">(private)</span>
                    )}
                  </label>
                ))
              )}
            </div>
            {repos.hasNextPage && (
              <Button
                type="button"
                variant="secondary"
                size="sm"
                className="self-start"
                disabled={repos.isFetchingNextPage}
                onClick={() => void repos.fetchNextPage()}
              >
                {repos.isFetchingNextPage ? "Loading more…" : "Load more"}
              </Button>
            )}
          </>
        )}
        <FieldError id={`${id}-repository-error`}>
          {errors.repository}
        </FieldError>
      </fieldset>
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
