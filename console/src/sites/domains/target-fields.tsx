import { LoadMore } from "@/components/load-more";
import { useQuery } from "@tanstack/react-query";

import type {
  DomainTarget,
  DomainTargetRequest,
  FunctionInfo,
  Site,
  SiteDeploymentId,
} from "@orvano/management";

import { LoadError } from "@/components/states/load-error";
import { loadFailed } from "@/components/states/load-failed";
import { Loading } from "@/components/states/loading";
import { Field, FieldLabel } from "@/components/ui/field";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import { management } from "@/lib/api/transport";

import {
  inProject,
  loaded,
  shortId,
  useDeploymentsQuery,
  sitesKey,
} from "../sites";

/** A domain's target as the form holds it (spec 0090, AC-12). */
export type TargetChoice = {
  kind: "none" | "site" | "function";
  site: string;
  /** A pinned ready deployment of the site, or "" for its production. */
  deployment: string;
  fn: string;
};

export const noTarget: TargetChoice = {
  kind: "none",
  site: "",
  deployment: "",
  fn: "",
};

/** A stored target as the form's choice. */
export function choiceOf(target: DomainTarget | null): TargetChoice {
  if (target?.kind === "site" && target.site) {
    return {
      ...noTarget,
      kind: "site",
      site: target.site,
      deployment: target.deployment_id ?? "",
    };
  }
  if (target?.kind === "function" && target.function) {
    return { ...noTarget, kind: "function", fn: target.function };
  }
  return noTarget;
}

/** The choice as the API's target, `null` to detach; a choice missing its pick answers a field error instead. */
export function requestOf(
  choice: TargetChoice,
): { target: DomainTargetRequest | null } | { error: string } {
  if (choice.kind === "site") {
    return choice.site
      ? {
          target: choice.deployment
            ? {
                site: choice.site,
                deployment_id: choice.deployment as SiteDeploymentId,
              }
            : { site: choice.site },
        }
      : { error: "Pick a site." };
  }
  if (choice.kind === "function") {
    return choice.fn
      ? { target: { function: choice.fn } }
      : { error: "Pick a function." };
  }
  return { target: null };
}

/** Every function of the project, all pages, for the target select. */
function useAllFunctions(project: string, enabled: boolean) {
  return useQuery({
    queryKey: ["functions", project, "all"],
    queryFn: async ({ signal }) => {
      const all: FunctionInfo[] = [];
      for await (const fn of management.function.listAll(
        { limit: 100 },
        inProject(project, signal),
      )) {
        all.push(fn);
      }
      return all;
    },
    enabled,
    retry: false,
  });
}

/** Every site of the project, all pages, for the target select (spec 0098, AC-10). */
function useAllSites(project: string, enabled: boolean) {
  return useQuery({
    queryKey: [...sitesKey(project), "all"],
    queryFn: async ({ signal }) => {
      const all: Site[] = [];
      for await (const site of management.site.listAll(
        { limit: 100 },
        inProject(project, signal),
      )) {
        all.push(site);
      }
      return all;
    },
    enabled,
    retry: false,
  });
}

/**
 * The target fields of the Add and Change target dialogs (spec 0090, AC-12): none, a site with an optional pinned
 * ready deployment, or a function. `error` shows on the pick the kind needs.
 */
export function TargetFields({
  id,
  project,
  value,
  onChange,
  error,
  disabled,
}: {
  id: string;
  project: string;
  value: TargetChoice;
  onChange: (next: TargetChoice) => void;
  error?: string;
  disabled?: boolean;
}) {
  const sites = useAllSites(project, value.kind === "site");
  const functions = useAllFunctions(project, value.kind === "function");
  const siteList = sites.data ?? [];

  return (
    <fieldset className="flex flex-col gap-3" disabled={disabled}>
      <legend className="mb-1 text-small font-medium text-ink">Target</legend>
      <div role="radiogroup" aria-label="Target kind" className="flex gap-4">
        {(
          [
            ["none", "None"],
            ["site", "A site"],
            ["function", "A function"],
          ] as const
        ).map(([kind, label]) => (
          <label
            key={kind}
            className="flex items-center gap-2 text-body text-ink"
          >
            <input
              type="radio"
              name={`${id}-kind`}
              value={kind}
              checked={value.kind === kind}
              className="accent-primary"
              onChange={() => onChange({ ...value, kind })}
            />
            {label}
          </label>
        ))}
      </div>
      {value.kind === "site" &&
        (sites.isPending ? (
          <Loading thing="the sites" />
        ) : sites.isError ? (
          <LoadError error={sites.error} retry={() => void sites.refetch()} />
        ) : (
          <>
            <Field data-invalid={error ? true : undefined}>
              <FieldLabel htmlFor={`${id}-site`}>Site</FieldLabel>
              <Select
                value={value.site}
                onValueChange={(site) =>
                  onChange({ ...value, site, deployment: "" })
                }
                disabled={disabled}
              >
                <SelectTrigger
                  id={`${id}-site`}
                  className="w-full"
                  aria-invalid={error ? true : undefined}
                  aria-describedby={`${id}-target-error`}
                >
                  <SelectValue
                    placeholder={
                      siteList.length === 0 ? "No sites yet" : "Pick a site"
                    }
                  />
                </SelectTrigger>
                <SelectContent>
                  {siteList.map((site) => (
                    <SelectItem key={site.id} value={site.name}>
                      {site.name}
                    </SelectItem>
                  ))}
                  {value.site &&
                    !siteList.some((site) => site.name === value.site) && (
                      <SelectItem value={value.site}>{value.site}</SelectItem>
                    )}
                </SelectContent>
              </Select>
            </Field>
            {value.site && (
              <PinnedDeployment
                key={value.site}
                id={id}
                project={project}
                site={value.site}
                value={value.deployment}
                onChange={(deployment) => onChange({ ...value, deployment })}
                disabled={disabled}
              />
            )}
          </>
        ))}
      {value.kind === "function" &&
        (functions.isPending ? (
          <Loading thing="the functions" />
        ) : functions.isError ? (
          <LoadError
            error={functions.error}
            retry={() => void functions.refetch()}
          />
        ) : (
          <Field data-invalid={error ? true : undefined}>
            <FieldLabel htmlFor={`${id}-function`}>Function</FieldLabel>
            <Select
              value={value.fn}
              onValueChange={(fn) => onChange({ ...value, fn })}
              disabled={disabled}
            >
              <SelectTrigger
                id={`${id}-function`}
                className="w-full"
                aria-invalid={error ? true : undefined}
                aria-describedby={`${id}-target-error`}
              >
                <SelectValue
                  placeholder={
                    functions.data.length === 0
                      ? "No functions yet"
                      : "Pick a function"
                  }
                />
              </SelectTrigger>
              <SelectContent>
                {functions.data.map((fn) => (
                  <SelectItem key={fn.id} value={fn.name}>
                    {fn.name}
                  </SelectItem>
                ))}
              </SelectContent>
            </Select>
          </Field>
        ))}
      <p
        id={`${id}-target-error`}
        className="text-small text-danger-ink empty:hidden"
      >
        {error}
      </p>
    </fieldset>
  );
}

/** The pinned deployment select: the site's production, or one of its loaded `ready` deployments. */
function PinnedDeployment({
  id,
  project,
  site,
  value,
  onChange,
  disabled,
}: {
  id: string;
  project: string;
  site: string;
  value: string;
  onChange: (deployment: string) => void;
  disabled?: boolean;
}) {
  const deployments = useDeploymentsQuery(project, site);
  const ready = loaded(deployments.data?.pages).filter(
    (d) => d.status === "ready",
  );
  const production = "production";

  if (loadFailed(deployments)) {
    return (
      <LoadError
        compact
        error={deployments.error}
        retry={() => void deployments.refetch()}
      />
    );
  }
  return (
    <Field>
      <FieldLabel htmlFor={`${id}-deployment`}>Deployment</FieldLabel>
      <Select
        value={value || production}
        onValueChange={(next) => onChange(next === production ? "" : next)}
        disabled={disabled || deployments.isPending}
      >
        <SelectTrigger
          id={`${id}-deployment`}
          className="w-full"
          aria-describedby={`${id}-deployment-help`}
        >
          <SelectValue />
        </SelectTrigger>
        <SelectContent>
          <SelectItem value={production}>Its production deployment</SelectItem>
          {ready.map((d) => (
            <SelectItem key={d.id} value={d.id}>
              {shortId(d.id)}
              {d.production ? " (production now)" : ""}
            </SelectItem>
          ))}
          {value && !ready.some((d) => d.id === value) && (
            <SelectItem value={value}>{shortId(value)}</SelectItem>
          )}
        </SelectContent>
      </Select>
      <p id={`${id}-deployment-help`} className="text-small text-ink-muted">
        Pinned to one deployment, the domain keeps serving it when production
        moves.
      </p>
      <LoadMore query={deployments} label="Load more deployments" compact />
    </Field>
  );
}
