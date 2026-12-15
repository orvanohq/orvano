import { serviceNav, siteDomainsPage, sitesNav } from "@/shell/nav";

/** What a site tab may keep in its address besides the project and the site (spec 0090). */
export type SiteAddress = {
  deployment?: string;
  /** A GitHub deploy's short commit, for the Deployments tab's status line (spec 0090, AC-10). */
  started?: string;
};

/** A site page's address (AC-3): the route with `?project=`, `?site=` and the tab's own state. */
export function siteHref(
  route: string,
  project: string,
  name: string,
  options: SiteAddress = {},
) {
  const params = new URLSearchParams({ project, site: name });
  for (const [key, value] of Object.entries(options)) {
    if (value) {
      params.set(key, value);
    }
  }
  return `${route}?${params.toString()}`;
}

/** A deployment's log sheet on the Deployments tab (AC-7). */
export function deploymentHref(
  project: string,
  name: string,
  deployment: string,
) {
  return siteHref(sitesNav.deployments.route, project, name, { deployment });
}

/** The site list (the Sites landing), with an optional deleted site's name for its status line. */
export function sitesHref(project: string, deleted?: string) {
  const params = new URLSearchParams({ project });
  if (deleted) {
    params.set("deleted", deleted);
  }
  return `${serviceNav.sites.route}?${params.toString()}`;
}

/** The Domains page (AC-12), with an optional filter and an open domain. */
export function domainsHref(
  project: string,
  options: { filter?: "failing"; domain?: string } = {},
) {
  const params = new URLSearchParams({ project });
  if (options.filter) {
    params.set("filter", options.filter);
  }
  if (options.domain) {
    params.set("domain", options.domain);
  }
  return `${siteDomainsPage.route}?${params.toString()}`;
}
