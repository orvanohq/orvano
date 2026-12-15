---
name: orvano-deploy-site
description: Use when you must put a static front end online on an Orvano server, such as a Vite, Astro or plain HTML site, a Next.js static export or a Flutter web build. Creates the site, deploys its build folder to a preview or production address, sets its public environment and rolls back.
license: MIT
compatibility: Needs an Orvano server, CLI and SDKs from the same release. An installed copy names that release in metadata.orvano-version.
---

# Deploy a static site on Orvano

A site is a name in a project. Each upload of a built folder becomes a deployment that never changes and is kept, with its own preview address. The site's production address points at one deployment, so promote and rollback only move that pointer and take effect at once.

## When to use

- The app's front end is ready and must be served from the Orvano server, for a preview or for production.
- You need a preview of a change, a promote, a rollback, or different settings for previews and production.
- A CI job must deploy a built folder.

Use another skill when: the front end needs server code (`orvano-functions`), or users must sign in on the deployed site (`orvano-auth-nextjs` or `orvano-auth-flutter`, then come back here). API keys do not reach sites in this release. A server rendered Next.js site deploys its source the same way (see the Next.js sites docs page); this skill covers static output.

## Before you deploy

- The person needs the developer role or higher in the project, and the server needs a sites domain (`ORVANO_SITES_DOMAIN` in Compose, default `sites.<ORVANO_DOMAIN>`, with a wildcard DNS record). If you are not sure the server has one, ask the person: only whoever runs the server can set it.
- Sites take a member's console session, a CLI login (`orvano login`) or an agent token with the sites write scope (the sites read scope to read only). Through MCP, use the site tools below; with the CLI, an agent token works for `sites deploy`, `promote` and `rollback`.
- Build first, then point the command at the build output, never at the project folder: the CLI does not read `.gitignore` and leaves out only `.git/`, `.orvano/`, `node_modules/` and `.DS_Store`.

| Framework                 | Build                                      | Folder to deploy |
| ------------------------- | ------------------------------------------ | ---------------- |
| Vite (React, Vue, Svelte) | `npm run build`                            | `dist`           |
| Astro                     | `npm run build`                            | `dist`           |
| Next.js                   | `next build` with `output: "export"` set   | `out`            |
| Flutter web               | `flutter build web`                        | `build/web`      |
| Plain HTML                | none                                       | the folder       |

Check the framework's own config for a changed output folder, and check that the folder holds `index.html` after the build.

## SDK calls

Deploy with the CLI. Make the site once, then deploy each build:

```bash
orvano sites create --name shop
npm run build
orvano sites deploy dist --site shop --spa
orvano sites deploy dist --site shop --spa --prod
```

`sites deploy` zips the folder (default the current one), uploads it and prints the deployment's ID and preview address, plus the production address with `--prod`:

```text
Deployed sdp_01jf8x6y0r0m7s5k2b9c3d4e5f: 14 files.
Preview: https://01jf8x6y0r0m7s5k2b9c3d4e5f--shop.sites.example.com
Production: https://shop.sites.example.com
```

| Flag                | What it does                                                                         |
| ------------------- | ------------------------------------------------------------------------------------ |
| `--site <name>`     | The site. Required.                                                                  |
| `--prod`            | Sends the new deployment to production at once. Without it only its preview serves it. |
| `--spa`             | The same as `--fallback index.html`: a route with no file gets the app's page.       |
| `--fallback <file>` | The file served with status `200` for a route with no file, such as `200.html`.      |
| `--dry-run`         | Zips and checks everything on the server, and deploys nothing.                       |
| `--json`            | Prints the result as JSON.                                                           |

Pass `--spa` for any app with a client side router, or deep links answer `404`. Leave it out for a site with a file per page.

Promote any deployment, or roll back. Rollback swaps production with the deployment it replaced, so a second rollback undoes the first:

```bash
orvano sites deployments list shop
orvano sites deployments promote shop sdp_01jf8x6y0r0m7s5k2b9c3d4e5f
orvano sites rollback shop
orvano sites get shop
```

A CI job without the CLI uploads the archive over HTTP, the same way `orvano sites deploy` does, with the person's CLI login token from the job's secret store:

<!-- sample: typescript/deploy-site.ts -->
```ts
// Uploads a built site as a new deployment, the way `orvano sites deploy` does, for a CI job that has Node but not the
// CLI. Pass --prod to send it to production at once, or --rollback (with no archive) to move production back to the
// deployment it replaced. Sites take a member's CLI login token (orl_..., from `orvano login`) in this release:
//   ORVANO_URL=https://orvano.example.com ORVANO_TOKEN=orl_... ORVANO_PROJECT=prj_... node deploy-site.ts shop dist.zip --prod
// The archive is a .zip or a .tar.gz of the built folder (dist, out or build); Orvano decides which from its first bytes.
import { readFile } from "node:fs/promises";

type Deployment = {
  id: string;
  url: string | null;
  production: boolean;
  file_count: number;
  total_bytes: number;
  fallback: string | null;
};

type Site = {
  name: string;
  url: string | null;
  production_deployment_id: string | null;
  previous_production_deployment_id: string | null;
};

type Problem = { code: string; detail: string; hint: string };

const url = process.env.ORVANO_URL;
const token = process.env.ORVANO_TOKEN;
const project = process.env.ORVANO_PROJECT;
const [site, archive, flag] = process.argv.slice(2);
if (!url || !token || !project || !site || !archive) {
  console.error(
    "Set ORVANO_URL, ORVANO_TOKEN and ORVANO_PROJECT, then pass the site's name and the archive's path (or --rollback).",
  );
  process.exit(2);
}

const base = `${url}/v1/sites/${encodeURIComponent(site)}`;
const headers = {
  Authorization: `Bearer ${token}`,
  "Orvano-Project": project,
  Accept: "application/json",
};

async function call<T>(path: string, init: RequestInit = {}): Promise<T> {
  const response = await fetch(`${base}${path}`, {
    ...init,
    headers: { ...headers, ...init.headers },
  });
  if (!response.ok) {
    // For example site_deployment.archive_invalid (422) naming the archive rule broken, or
    // site.no_previous_deployment (409) on a rollback with nothing to go back to.
    const problem = (await response.json()) as Problem;
    throw new Error(`${problem.code}: ${problem.detail} ${problem.hint}`);
  }
  return (await response.json()) as T;
}

if (archive === "--rollback") {
  // Production and the previous deployment swap places, so a second rollback undoes the first.
  const rolledBack = await call<Site>("/rollback", {
    method: "POST",
    headers: { "Idempotency-Key": crypto.randomUUID() },
  });
  console.log(
    `${rolledBack.name} now serves ${rolledBack.production_deployment_id} at ${rolledBack.url}.`,
  );
  process.exit(0);
}

// One multipart part named archive. fallback=index.html serves the app's page for every route with no file, the way a
// single page app needs. The Idempotency-Key makes a retried upload answer the same deployment.
const query = new URLSearchParams({ fallback: "index.html" });
if (flag === "--prod") query.set("promote", "true");
const form = new FormData();
form.append("archive", new Blob([await readFile(archive)]), "site.zip");
const deployment = await call<Deployment>(`/deployments?${query}`, {
  method: "POST",
  body: form,
  headers: { "Idempotency-Key": crypto.randomUUID() },
});

console.log(
  `Deployment ${deployment.id}: ${deployment.file_count} files, ${deployment.total_bytes} bytes.`,
);
console.log(`Preview: ${deployment.url}`);
if (deployment.production) {
  const current = await call<Site>("");
  console.log(`Production: ${current.url}`);
}
```

What to take from it: one `multipart/form-data` part named `archive` (a `.zip` or `.tar.gz`) to the site's deployments, `promote=true` for production, `fallback=index.html` for a single page app, and an `Idempotency-Key` so a retried upload answers the same deployment instead of making a second one. Errors are problem+json with a stable `code` and a `hint`.

## From an agent over MCP

With the Orvano MCP server connected, deploy without the CLI or an archive:

| Tool                      | Use it to                                                                                  |
| ------------------------- | ------------------------------------------------------------------------------------------ |
| `create_site`             | Make the site once: `name` and `framework` (`static`); set environment values with the CLI |
| `deploy_site`             | Send the built files: `site`, `files` (each `path` and `content`), `fallback`, `promote`   |
| `get_deployment_status`   | Read `status`, `failure`, `url` (the preview) and `production` for `site` and `deployment` |
| `get_site_build_logs`     | Follow a Next.js build until it ends                                                       |
| `promote_site_deployment` | Put a ready deployment on production at once                                               |
| `rollback_site`           | Undo the last promote                                                                      |
| `list_sites`, `get_site`  | Read the production address                                                                |

Each file in `files` is text as it is, or base64 with `"encoding": "base64"` for images and fonts. Read the files from the build output folder, never the project folder. One call takes at most 1,000 files, and the MCP server caps a whole call at 1 MiB by default (about 700 KiB of files, `request.too_large`); a larger build goes through `orvano sites deploy` instead. Pass `fallback: "index.html"` for a client side router, and `promote: true` only when the person asked for production. A static deployment is `ready` at once; read `get_deployment_status` and give the person its `url`. A Next.js site needs the token's `admin` scope to deploy, promote or roll back (`agent.approval_required` without it). `delete_site` only asks: the delete waits for a person on the Approvals page.

## Addresses

With the sites domain sites.example.com:

| Address                                                      | Serves                                                         |
| ------------------------------------------------------------ | -------------------------------------------------------------- |
| `https://shop.sites.example.com`                             | Production, or `404` before the first promote                  |
| `https://01jf8x6y0r0m7s5k2b9c3d4e5f--shop.sites.example.com` | That one deployment, for ever: its ID without `sdp_`, `--`, the name |

A site name is 1 to 30 lowercase letters, digits and hyphens, starts and ends with a letter or digit, never holds `--`, and is unique across the whole server. Names such as `admin`, `api`, `app`, `console`, `docs`, `www` and `orvano` are kept for the server.

A path is served in this order: a folder's `index.html` for `/` or a trailing `/`, the exact file, a `308` to the folder when it has an `index.html`, the path plus `.html`, the fallback for a last part with no dot, then the root `404.html` with status `404`. Paths are case sensitive. Orvano adds no `Content-Security-Policy`; set one in a `<meta>` tag.

## Environment variables

A site has two sets of public variables: `env_production` for the production address and `env_preview` for every preview, so one build talks to staging on its preview and to production once promoted, with no rebuild.

```bash
orvano sites update shop --data '{"env_production":{"API_URL":"https://api.example.com"},"env_preview":{"API_URL":"https://staging.example.com"}}'
```

The page loads `<script src="/__orvano/env.js"></script>` before the app and reads `window.__ORVANO_ENV__`, or fetches `/__orvano/env.json`. Both add `ORVANO_ENVIRONMENT`, `production` or `preview`. Names match `^[A-Z][A-Z0-9_]{0,63}$` and never start with `ORVANO_`; at most 100 names and 32 KiB per set (`422` `site.env_invalid`). A change reaches pages within 5 seconds. The Orvano server URL and project ID belong here or in the build; nothing secret does.

## Sign in and API calls from the site

The site's pages call the Orvano API from a browser, so the project needs the site's exact origin as a `web` platform, or the browser hides every answer. A web identifier is an exact origin with no `*`, so each preview address is its own origin. Registering one is the person's call:

```bash
orvano platforms create --type web --name Shop --identifier https://shop.sites.example.com
```

Site hosts never reach `/v1`, `/console` or `/mcp`, read no credential and set no cookie, so the SDK keeps the session in the page's storage as usual.

## Common mistakes

- Deploying the project folder instead of the build output. The CLI does not read `.gitignore`, so sources and `.env` files would go online.
- Putting a secret, a server key `ork_`, an agent token `ora_` or a password in `env_production` or `env_preview`. Anyone who opens the site can read them; secrets belong in function secrets (`orvano-functions`).
- Forgetting `--spa` for a client side router, so a reload on `/users/7` answers `404`. The fallback applies only to a path whose last part has no dot.
- Expecting a deploy without `--prod` to change production. It only makes a preview; promote it, or deploy with `--prod`.
- Trying the deploy with an API key. Sites take a member's login or an agent token with the sites write scope, never a server key.
- Setting environment values as an agent. `create_site` with `env_production` or `env_preview` answers `403` `site.env_people_only`, and every site an agent reads shows names with empty values (`env_withheld: true`). Create the site without them, then set them with `orvano sites update` when the CLI runs under the person's own login, or ask the person.
- Calling the API from the site with no `web` platform for its origin, so every answer is hidden by the browser.
- Uploading past the caps: 100 MiB zipped (`413` `site_deployment.archive_too_large`), 512 MiB or 20,000 files unpacked, 20 sites and 5,120 MiB stored per project (`409` `site.storage_limit_reached`). A link, a `..` path, a duplicate path or a file under `/__orvano/` answers `422` `site_deployment.archive_invalid`.
- Running two uploads to one site at once. The second answers `429` `site_deployment.upload_busy`; wait a few seconds and send it again.
- Rolling back when production has no deployment to go back to: `409` `site.no_previous_deployment`. Promote a deployment by its ID instead.

## Before you finish

- [ ] The build ran, and the deployed folder is its output with an `index.html` at the root.
- [ ] The preview address serves the app, deep links included, before anything goes to production.
- [ ] Production was promoted only when the person asked for it, and you gave them both addresses.
- [ ] `env_production` and `env_preview` hold only public values, and no server key, agent token or secret is in the build or the repository.
- [ ] The site's origin is a `web` platform of the project if its pages call the API, and every table and bucket they use has rules set.
- [ ] Types were regenerated after the last schema change, and the app builds.
