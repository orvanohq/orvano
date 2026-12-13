import { functionSecretsPage, functionsNav, serviceNav } from "@/shell/nav";

/** What a function tab may keep in its address besides the project and the function (spec 0068). */
export type FunctionAddress = {
  build?: string;
  run?: string;
  outcome?: string;
  level?: string;
  q?: string;
};

/** A function page's address (AC-3): the route with `?project=`, `?function=` and the tab's own state. */
export function functionHref(
  route: string,
  project: string,
  name: string,
  options: FunctionAddress = {},
) {
  const params = new URLSearchParams({ project, function: name });
  for (const [key, value] of Object.entries(options)) {
    if (value) {
      params.set(key, value);
    }
  }
  return `${route}?${params.toString()}`;
}

/** A build's log sheet on the Deployments tab (AC-6). */
export function buildHref(project: string, name: string, build: string) {
  return functionHref(functionsNav.deployments.route, project, name, {
    build,
  });
}

/** A run's sheet on the Runs tab (AC-9). */
export function runHref(project: string, name: string, run: string) {
  return functionHref(functionsNav.runs.route, project, name, { run });
}

/** The function list (the Functions landing). */
export function functionsHref(project: string) {
  return `${serviceNav.functions.route}?${new URLSearchParams({ project }).toString()}`;
}

/** The Secrets page (AC-15). */
export function secretsHref(project: string) {
  return `${functionSecretsPage.route}?${new URLSearchParams({ project }).toString()}`;
}
