import { useState } from "react";

import type { GitHubInstallation, GitHubRepository } from "@orvano/management";

import { LoadError } from "@/components/states/load-error";
import { Loading } from "@/components/states/loading";
import { Button } from "@/components/ui/button";
import { Field, FieldError, FieldLabel } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";

import { useRepositories } from "./github";

/** Flattens a paged list. */
function loaded<T>(pages: { data: readonly T[] }[] | undefined): T[] {
  return pages?.flatMap((page) => page.data) ?? [];
}

/**
 * The GitHub account picker of a link form (spec 0068, AC-14; spec 0090, AC-10): one installation of the App. `id` is
 * the form's own ID prefix.
 */
export function InstallationPicker({
  id,
  installations,
  value,
  onChange,
  disabled,
}: {
  id: string;
  installations: readonly GitHubInstallation[];
  value: number | null;
  onChange: (installation: number) => void;
  disabled?: boolean;
}) {
  return (
    <Field>
      <FieldLabel htmlFor={`${id}-installation`}>GitHub account</FieldLabel>
      <Select
        value={value === null ? "" : String(value)}
        onValueChange={(next) => onChange(Number(next))}
        disabled={disabled}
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
  );
}

/**
 * The repository picker of a link form (spec 0068, AC-14; spec 0090, AC-10): the installation's repositories, live
 * from GitHub, as radios with a search over the loaded ones and Load more. Picking one hands the repository to
 * `onChange`, so the form can prefill its branch with `default_branch`.
 */
export function RepositoryPicker({
  id,
  installation,
  value,
  onChange,
  error,
  disabled,
}: {
  id: string;
  installation: number | null;
  /** The picked repository's full name, or "". */
  value: string;
  onChange: (repository: GitHubRepository) => void;
  error?: string;
  disabled?: boolean;
}) {
  const [search, setSearch] = useState("");
  const [searched, setSearched] = useState(installation);
  // A new account starts with an empty search (adjusted during render, not keyed, so focus stays put).
  if (searched !== installation) {
    setSearched(installation);
    setSearch("");
  }
  const repos = useRepositories(installation);
  const list = loaded(repos.data?.pages);
  const shown = list.filter((r) =>
    r.full_name.toLowerCase().includes(search.trim().toLowerCase()),
  );

  return (
    <fieldset
      className="flex flex-col gap-2"
      aria-describedby={`${id}-repository-error`}
      aria-invalid={error ? true : undefined}
      disabled={installation === null || disabled}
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
                    checked={value === r.full_name}
                    className="accent-primary"
                    onChange={() => onChange(r)}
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
      <FieldError id={`${id}-repository-error`}>{error}</FieldError>
    </fieldset>
  );
}
