import {
  useInfiniteQuery,
  useQuery,
  useQueryClient,
} from "@tanstack/react-query";
import { OrvanoApiError } from "orvano";

import type {
  CreateDomainRequest,
  CreateSiteRequest,
  Domain,
  DomainTarget,
  EventActor,
  ProjectId,
  SetSiteGitHubLinkRequest,
  Site,
  SiteAlias,
  SiteDeployment,
  SiteDeploymentId,
  UpdateDomainRequest,
  UpdateSiteRequest,
} from "@orvano/management";

import { longCalls, management } from "@/lib/api/transport";

/** The call options every sites call sends: the project as `Orvano-Project` (spec 0012). */
export function inProject(project: string, signal?: AbortSignal) {
  return { project: project as ProjectId, signal };
}

/** Every loaded item of an infinite list, in order. */
export function loaded<T>(pages: { data: readonly T[] }[] | undefined): T[] {
  return pages?.flatMap((page) => page.data) ?? [];
}

// Cache keys (spec 0090). Everything of one site sits under `siteKey`, so one invalidation reads it all again.

/** A project's site list. */
export function sitesKey(project: string) {
  return ["sites", project] as const;
}

/** Every query of one project's sites, for a change made elsewhere (an approved `site_delete`, spec 0090, AC-17). */
export function allSitesKey(project: string) {
  return ["site", project] as const;
}

/** One site and everything under it (deployments, logs, aliases, link). */
export function siteKey(project: string, name: string) {
  return ["site", project, name] as const;
}

/** One site's own record (`site.get`). */
export function siteInfoKey(project: string, name: string) {
  return [...siteKey(project, name), "info"] as const;
}

/** One site's deployments. */
export function deploymentsKey(project: string, name: string) {
  return [...siteKey(project, name), "deployments"] as const;
}

/** One site's branch and pull request aliases. */
export function aliasesKey(project: string, name: string) {
  return [...siteKey(project, name), "aliases"] as const;
}

/** One site's GitHub link. */
export function siteLinkKey(project: string, name: string) {
  return [...siteKey(project, name), "github-link"] as const;
}

/** The project's custom domains. */
export function domainsKey(project: string) {
  return ["domains", project] as const;
}

// Reads.

/** `site.list`, 50 a page, by name (AC-1): the panel and the landing read this one query. */
export function useSitesQuery(project: string) {
  return useInfiniteQuery({
    queryKey: sitesKey(project),
    queryFn: ({ pageParam, signal }) =>
      management.site.list(
        pageParam ? { cursor: pageParam, limit: 50 } : { limit: 50 },
        inProject(project, signal),
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/** Whether a deployment is still queued or building. */
export function isActive(deployment: Pick<SiteDeployment, "status">): boolean {
  return deployment.status === "queued" || deployment.status === "building";
}

/** Whether any loaded deployment of the site is queued or building (AC-5's poll). */
function anyActive(
  data: { pages: { data: readonly SiteDeployment[] }[] } | undefined,
): boolean {
  return data?.pages.some((page) => page.data.some(isActive)) ?? false;
}

/** `site.get` (AC-3). While a listed deployment is active it reads again every 3 seconds, with the list (AC-5). */
export function useSite(project: string, name: string) {
  const client = useQueryClient();
  return useQuery({
    queryKey: siteInfoKey(project, name),
    queryFn: ({ signal }) =>
      management.site.get(name, inProject(project, signal)),
    enabled: name !== "",
    retry: false,
    refetchInterval: () =>
      anyActive(
        client.getQueryData<{ pages: { data: SiteDeployment[] }[] }>(
          deploymentsKey(project, name),
        ),
      )
        ? 3_000
        : false,
  });
}

/** How long the Deployments tab waits for a GitHub Deploy now's deployment to show (AC-10). */
export const startedWaitMs = 120_000;

/** Whether a deployment came from the GitHub commit a Deploy now started (`commit` is its first 7 or more characters). */
export function isFromCommit(d: SiteDeployment, commit: string): boolean {
  return d.git?.commit.startsWith(commit) ?? false;
}

/**
 * `site_deployment.list`, newest first, 20 a page (AC-5). While a loaded deployment is queued or building and the
 * browser tab is visible, it reads again every 3 seconds; it stops when none is. With `waitFor` (a Deploy now's commit
 * and when it started, AC-10) it also reads every 3 seconds until a deployment of that commit shows, for at most
 * `startedWaitMs`.
 */
export function useDeploymentsQuery(
  project: string,
  name: string,
  waitFor?: { commit: string; since: number } | null,
) {
  return useInfiniteQuery({
    queryKey: deploymentsKey(project, name),
    queryFn: ({ pageParam, signal }) =>
      management.siteDeployment.list(
        name,
        pageParam ? { cursor: pageParam, limit: 20 } : { limit: 20 },
        inProject(project, signal),
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
    refetchInterval: (query) =>
      anyActive(query.state.data) ||
      (waitFor &&
        Date.now() - waitFor.since < startedWaitMs &&
        !loaded(query.state.data?.pages).some((d) =>
          isFromCommit(d, waitFor.commit),
        ))
        ? 3_000
        : false,
  });
}

/** `site_deployment.get` for the log sheet's header (AC-7), read again every 3 seconds while it is active. */
export function useDeployment(
  project: string,
  name: string,
  deployment: string | null,
) {
  return useQuery({
    queryKey: [...siteKey(project, name), "deployment", deployment],
    queryFn: ({ signal }) =>
      management.siteDeployment.get(
        name,
        (deployment ?? "") as SiteDeploymentId,
        inProject(project, signal),
      ),
    enabled: deployment !== null,
    retry: false,
    refetchInterval: (query) =>
      query.state.data && isActive(query.state.data) ? 3_000 : false,
  });
}

/** `site_alias.list`, every page (AC-8). */
export function useAliases(project: string, name: string) {
  return useQuery({
    queryKey: aliasesKey(project, name),
    queryFn: async ({ signal }) => {
      const all: SiteAlias[] = [];
      for await (const alias of management.siteAlias.listAll(
        name,
        { limit: 100 },
        inProject(project, signal),
      )) {
        all.push(alias);
      }
      return all;
    },
    retry: false,
  });
}

/**
 * `site_github_link.get` (AC-8, AC-10): the link, or `null` when the site has none (its `404`
 * `site_github_link.not_found` is that state, not an error).
 */
export function useSiteLink(project: string, name: string, enabled = true) {
  return useQuery({
    queryKey: siteLinkKey(project, name),
    queryFn: async ({ signal }) => {
      try {
        return await management.siteGithubLink.get(
          name,
          inProject(project, signal),
        );
      } catch (error) {
        if (
          error instanceof OrvanoApiError &&
          error.code === "site_github_link.not_found"
        ) {
          return null;
        }
        throw error;
      }
    },
    enabled,
    retry: false,
  });
}

/** `domain.list`, 50 a page, with Load more (AC-12). */
export function useDomainsQuery(project: string) {
  return useInfiniteQuery({
    queryKey: [...domainsKey(project), "pages"],
    queryFn: ({ pageParam, signal }) =>
      management.domain.list(
        pageParam ? { cursor: pageParam, limit: 50 } : { limit: 50 },
        inProject(project, signal),
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/** One domain (`domain.get`), for its detail sheet (AC-12). */
export function useDomain(project: string, name: string | null) {
  return useQuery({
    queryKey: [...domainsKey(project), "one", name],
    queryFn: ({ signal }) =>
      management.domain.get(name ?? "", inProject(project, signal)),
    enabled: name !== null,
    retry: false,
  });
}

/** Every domain of the project, all pages, for a filter that must miss none (AC-11's domains on a site). */
export function useAllDomains(project: string) {
  return useQuery({
    queryKey: [...domainsKey(project), "all"],
    queryFn: async ({ signal }) => {
      const all: Domain[] = [];
      for await (const domain of management.domain.listAll(
        { limit: 100 },
        inProject(project, signal),
      )) {
        all.push(domain);
      }
      return all;
    },
    retry: false,
  });
}

// Changes.

export function createSite(project: string, body: CreateSiteRequest) {
  return management.site.create(body, inProject(project));
}

export function updateSite(
  project: string,
  name: string,
  body: UpdateSiteRequest,
) {
  return management.site.update(name, body, inProject(project));
}

export function deleteSite(project: string, name: string) {
  return management.site.delete(name, inProject(project));
}

export function rollbackSite(project: string, name: string) {
  return management.site.rollback(name, inProject(project));
}

export function promoteDeployment(
  project: string,
  name: string,
  deployment: SiteDeploymentId,
) {
  return management.siteDeployment.promote(
    name,
    deployment,
    inProject(project),
  );
}

/** `site_deployment.create` with the archive, through the long call transport (AC-4; spec 0068, AC-17). */
export function uploadDeployment(
  project: string,
  name: string,
  archive: File,
  options: { promote: boolean; fallback: string | null },
  signal: AbortSignal,
) {
  return longCalls.siteDeployment.create(
    name,
    { archive },
    options.fallback
      ? { promote: options.promote, fallback: options.fallback }
      : { promote: options.promote },
    inProject(project, signal),
  );
}

export function setSiteLink(
  project: string,
  name: string,
  body: SetSiteGitHubLinkRequest,
) {
  return management.siteGithubLink.set(name, body, inProject(project));
}

export function removeSiteLink(project: string, name: string) {
  return management.siteGithubLink.delete(name, inProject(project));
}

export function deploySiteLink(
  project: string,
  name: string,
  branch: string | null,
) {
  return management.siteGithubLink.deploy(
    name,
    branch ? { branch } : {},
    inProject(project),
  );
}

export function createDomain(project: string, body: CreateDomainRequest) {
  return management.domain.create(body, inProject(project));
}

export function updateDomain(
  project: string,
  domain: string,
  body: UpdateDomainRequest,
) {
  return management.domain.update(domain, body, inProject(project));
}

export function deleteDomain(project: string, domain: string) {
  return management.domain.delete(domain, inProject(project));
}

export function verifyDomain(project: string, domain: string) {
  return management.domain.verify(domain, inProject(project));
}

// Words (spec 0090, "Value sourcing").

/** The server's site name rule (spec 0076): lowercase letters, digits and single hyphens, at most 30 characters. */
export const siteNamePattern = /^[a-z0-9](?:[a-z0-9-]{0,28}[a-z0-9])?$/;

/** A framework in words. */
export function frameworkText(framework: string): string {
  return framework === "static"
    ? "Static"
    : framework === "nextjs"
      ? "Next.js"
      : framework;
}

/** A prefixed ID's short form: its prefix and the first 8 characters after it (`sdp_01jf8k2m`). */
export function shortId(id: string): string {
  const at = id.indexOf("_");
  return at < 0 ? id.slice(0, 8) : id.slice(0, at + 9);
}

/** A tenant address only when it is `http` or `https` (AC-1); anything else renders as text. */
export function tenantUrl(url: string | null | undefined): string | null {
  return url && (url.startsWith("https://") || url.startsWith("http://"))
    ? url
    : null;
}

const statusWords: Readonly<Record<string, string>> = {
  ready: "Ready",
  queued: "Queued",
  building: "Building",
  failed: "Failed",
  expired: "Expired",
};

/** A deployment's status in words; another status reads as itself. */
export function deploymentStatusText(status: string): string {
  return statusWords[status] ?? status;
}

const failureWords: Readonly<Record<string, string>> = {
  timeout: "The build took too long",
  out_of_memory: "The build ran out of memory",
  disk_limit: "The build used too much disk",
  start_failed: "The build could not start",
  source_invalid: "The source breaks a rule",
  source_too_large: "The source is too large",
  source_missing: "The source is missing",
  runtime_unavailable: "The Node.js runtime is not available",
  queue_timeout: "The build waited too long to start",
  executor_unavailable: "The executor could not be reached",
  interrupted: "The build was interrupted",
  internal: "Something went wrong in Orvano",
  source_unavailable: "GitHub refused the download",
  limit_reached: "A deployment limit was reached",
};

/** A deployment's failure in words (AC-5, AC-7); an unknown reason reads as itself. */
export function failureText(
  failure: NonNullable<SiteDeployment["failure"]>,
): string {
  if (failure.reason === "exit_code") {
    return failure.exit_code === null
      ? "The build command failed"
      : `The build command failed (exit ${failure.exit_code})`;
  }
  return failureWords[failure.reason] ?? failure.reason;
}

const creatorWords: Readonly<Record<string, string>> = {
  account: "Member",
  agent: "Agent",
  system: "System",
  github: "GitHub",
};

/** Who made a deployment in words (AC-5); another type reads as itself. */
export function creatorText(actor: EventActor): string {
  return creatorWords[actor.type] ?? actor.type;
}

/** Where a deployment came from (AC-5): an upload, or GitHub with its repository, branch and short commit. */
export function sourceText(deployment: Pick<SiteDeployment, "git">): string {
  const git = deployment.git;
  return git
    ? `GitHub ${git.repository}@${git.branch} ${git.commit.slice(0, 7)}`
    : "Upload";
}

/** A size in words: `512 B`, `1.2 KB`, `3.4 MB`. */
export function bytesText(bytes: number): string {
  if (bytes < 1_024) {
    return `${bytes} B`;
  }
  if (bytes < 1_024 * 1_024) {
    return `${(bytes / 1_024).toFixed(1)} KB`;
  }
  return `${(bytes / 1_024 / 1_024).toFixed(1)} MB`;
}

/**
 * Whether a domain is verified with failing checks (AC-12): the one console copy of the server's `FailingDomainsReader`
 * rule, which the Overview's failing domains issue counts (spec 0084).
 */
export function isFailingDomain(domain: Domain): boolean {
  return (
    domain.status === "verified" && domain.verification.failing_since !== null
  );
}

/** A domain's target in words (AC-12). */
export function targetText(target: DomainTarget | null): string {
  if (!target) {
    return "No target";
  }
  if (target.kind === "site" && target.site) {
    return target.deployment_id
      ? `Site ${target.site}, pinned to ${shortId(target.deployment_id)}`
      : `Site ${target.site}`;
  }
  if (target.kind === "function" && target.function) {
    return `Function ${target.function}`;
  }
  return "No target";
}

const checkWords: Readonly<Record<string, string>> = {
  verified: "Record found",
  record_missing: "Record not found",
  dns_error: "The DNS lookup failed",
  held_elsewhere: "Verified by another project",
};

/** A domain check's result in words; another result reads as itself. */
export function checkResultText(result: string): string {
  return checkWords[result] ?? result;
}

/** The domains whose target is the site `name` (AC-11). */
export function domainsOfSite(domains: readonly Domain[], name: string) {
  return domains.filter(
    (d) => d.target?.kind === "site" && d.target.site === name,
  );
}

/** A site's `Site` answer put in the cache with the list read again, after a change. */
export function useSiteSaved(project: string, name: string) {
  const client = useQueryClient();
  return (next: Site) => {
    client.setQueryData(siteInfoKey(project, name), next);
    void client.invalidateQueries({ queryKey: sitesKey(project) });
  };
}
