import type {
  Domain,
  Site,
  SiteAlias,
  SiteDeployment,
  SiteGitHubLink,
} from "@orvano/management";

import { page, type ApiMock } from "./fixtures";
import { projectPath } from "./helpers";

/** The sites of `sampleProject` (spec 0090). */
export const siteId = "sit_01jf8k2m4q0000000000000001";
export const prodId = "sdp_01jf8k2m4q0000000000000001";
export const prevId = "sdp_01jf9a7b3c0000000000000002";
export const previewId = "sdp_01jfab12cd0000000000000003";
export const accountId = "acc_01jf8k2m4q0000000000000009";
export const domainId = "dom_01jf8k2m4q0000000000000001";

/** A static site `web` on production with a previous deployment to roll back to. */
export function site(extra: Partial<Site> = {}): Site {
  return {
    id: siteId,
    name: "web",
    url: "https://web.sites.example.test",
    production_deployment_id: prodId,
    previous_production_deployment_id: prevId,
    env_production: { API_URL: "https://api.example.test" },
    env_preview: {},
    created_at: "2026-12-01T10:00:00.000000Z",
    updated_at: "2026-12-02T10:00:00.000000Z",
    framework: "static",
    env_withheld: false,
    ...extra,
  } as Site;
}

/** A ready static deployment of `web`, on production. */
export function siteDeployment(
  extra: Partial<SiteDeployment> = {},
): SiteDeployment {
  return {
    id: prodId,
    site_id: siteId,
    site: "web",
    url: "https://sdp-01jf8k2m.web.sites.example.test",
    production: true,
    archive_format: "zip",
    file_count: 12,
    total_bytes: 20_480,
    fallback: null,
    created_by: { type: "account", id: accountId },
    created_at: "2026-12-02T10:00:00.000000Z",
    kind: "static",
    status: "ready",
    failure: null,
    promote_on_ready: false,
    started_at: null,
    finished_at: null,
    log_lines: 0,
    log_truncated: false,
    source: "upload",
    git: null,
    ...extra,
  } as SiteDeployment;
}

export function alias(extra: Partial<SiteAlias> = {}): SiteAlias {
  return {
    label: "feature-login",
    url: "https://feature-login.web.sites.example.test",
    kind: "branch",
    branch: "feature/login",
    pull_request: null,
    deployment_id: previewId,
    closed: false,
    updated_at: "2026-12-02T10:00:00.000000Z",
    ...extra,
  } as SiteAlias;
}

export function siteLink(extra: Partial<SiteGitHubLink> = {}): SiteGitHubLink {
  return {
    site_id: siteId,
    site: "web",
    repository_id: 42,
    repository: "acme/web",
    production_branch: "main",
    folder: "",
    previews: "all",
    last_deployment: null,
    created_at: "2026-12-01T10:00:00.000000Z",
    updated_at: "2026-12-01T10:00:00.000000Z",
    ...extra,
  } as SiteGitHubLink;
}

/** A pending domain pointed at `web`. */
export function domain(extra: Partial<Domain> = {}): Domain {
  return {
    id: domainId,
    domain: "www.example.com",
    url: "https://www.example.com",
    status: "pending",
    active: false,
    target: { kind: "site", site: "web", deployment_id: null, function: null },
    verification: {
      record_name: "_orvano-challenge.www.example.com",
      record_type: "TXT",
      record_value: "orvano-verify=abc123",
      checked_at: null,
      result: null,
      failing_since: null,
      next_check_at: "2026-12-02T10:05:00.000000Z",
    },
    routing: [{ record_type: "CNAME", record_value: "sites.example.test" }],
    verified_at: null,
    created_at: "2026-12-01T10:00:00.000000Z",
    updated_at: "2026-12-01T10:00:00.000000Z",
    ...extra,
  } as Domain;
}

/** A Sites page path with `?site=`. */
export function sitePath(tab = "", name = "web", extra = "") {
  return `${projectPath(`/project/sites/${tab}`)}&site=${name}${extra}`;
}

/** Answers the list, the site and its empty tabs for `value`. */
export function answerSite(
  api: ApiMock,
  value: Site = site(),
  deployments: SiteDeployment[] = [
    siteDeployment(),
    siteDeployment({
      id: prevId,
      production: false,
      created_at: "2026-12-01T10:00:00.000000Z",
      url: "https://sdp-01jf9a7b.web.sites.example.test",
    }),
  ],
) {
  api.set("GET /v1/sites", { status: 200, body: page([value]) });
  api.set(`GET /v1/sites/${value.name}`, { status: 200, body: value });
  api.set(`GET /v1/sites/${value.name}/deployments`, {
    status: 200,
    body: page(deployments),
  });
  api.set(`GET /v1/sites/${value.name}/aliases`, {
    status: 200,
    body: page([]),
  });
}
