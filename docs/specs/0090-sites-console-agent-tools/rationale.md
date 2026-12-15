# 0090. Rationale: Sites console and agent tools

## Context

Specs 0076, 0082, 0083 and 0087 shipped static sites, Next.js sites, custom domains and GitHub deploys with a full management API, a CLI deploy command and docs, but the console's Sites page is still a stub and no site operation is open to agents. Each of those specs deferred the same three things to feature 85: the console, the agent marks with their MCP tools, and the `site_delete` approval kind (spec 0067 named it too). The project's goal for M8 is that a developer can ask a coding agent to build and ship an app on Orvano; today the agent can build the backend but must hand the front end deploy to a person.

The agent side has two constraints that shape it. First, MCP tools take JSON, while `site_deployment.create` takes a multipart archive, so an agent connected over `/mcp` cannot upload a site at all; functions solved the same problem in spec 0060 with an inline `function.deploy`. Second, a site's environment variables are stored and answered in plain text to members. On a static site they are public anyway (`/__orvano/env.js`), but a Next.js site's server code reads them from `process.env`, so people may put values there that should not reach a model's context; the rule since spec 0067 is that no answer to an agent carries a secret value.

The console side follows the patterns the Functions area (spec 0068) set: a panel and a table, tabs per item, a long call transport for uploads, a polled build log sheet, the failure rule, WCAG AA with axe tests. Custom domains are a project wide list whose targets are sites or functions, and the Overview page (spec 0084) already counts failing domains but links to the docs because no console page exists.

The CLI already deploys, lists and rolls back; promote lives under `orvano sites deployments promote`, while the scope names `orvano sites promote`.

## Options considered

### Option 1: Functions shaped Sites area, project Domains page, site tools with an inline deploy and a delete approval (chosen)

The Sites area mirrors Functions: a site panel with a Domains link at its foot, five tabs per site (Deployments, Previews, Environment, GitHub, Settings). Agents get marks and tools on the site and deployment operations, a new `site.deploy` taking files as JSON and feeding the same upload core, and `site.request_delete` through a `site_delete` approval. Env values are withheld from every `Site` answer to an agent. Promote becomes `orvano sites promote`.

**Pros**:
- Reuses the Functions area's layout, transport, log reader and failure rule, so the two areas behave alike.
- The inline deploy shares the upload core and archive reader, so caps, quota and checks cannot drift.
- Closes every deferred item that keeps the M8 agent goal from working, while domains and GitHub link tools stay with people.

**Cons**:
- Two new operations, a new approval kind and an `InitialAi` regeneration; a larger PR than a console only feature.
- An inline deploy is small (5 MiB, 1 MiB through `/mcp` by default); larger sites need the CLI.

### Option 2: Console only, agents through the CLI

Build only the console, add agent marks to the existing operations so `orvano sites deploy` works with an agent token, and add no MCP tool.

**Pros**:
- No new operation, no approval kind, no contract shape change beyond the marks.
- The CLI's archive upload has no 1 MiB MCP limit.

**Cons**:
- An agent connected only over MCP (Claude, ChatGPT, Cursor through OAuth) cannot deploy a site at all, which misses the scope's `deploy_site` and `get_deployment_status`.
- Site deletes by agents would have no safe path.

### Option 3: Everything, including domain and GitHub link agent tools

Option 1 plus agent tools for domains (with a `domain_delete` approval for a delete or a retarget of a verified domain) and for the site GitHub link and aliases, as specs 0083 and 0087 pencilled in.

**Pros**:
- Closes every follow up those specs left.

**Cons**:
- Two approval kinds instead of one, and domain retargeting under approval is a design of its own (a pinned deployment, a function target, the transfer rules).
- The engineer chose to keep feature 85 focused and record these for later.

## Rationale

The scope's done line is the deciding force: the console pages, the four CLI verbs and two named MCP tools. Option 2 cannot meet it, since a remote MCP client has no way to send a multipart body, and spec 0060 already proved the inline shape for functions. Option 1 meets it with the smallest new surface that is still safe: one inline deploy that hands its bytes to the existing core, and one delete through the approval queue that every earlier spec reserved.

The engineer chose, on each product question, the recommended answer: agents move production directly (as `activate_function_deployment` does, since it is instant and reversible), the full site tool set including a delete that asks a person, env names only with no env changes by agents, a Domains page in the Sites area plus a per site list, and the five tabs. Domain and GitHub link agent tools were deferred to keep the PR focused (Option 3's cost). Withholding env values with a flag (`env_withheld`) instead of leaving the operations out keeps `list_sites`, `get_site` and the production moves usable while the rule of spec 0067 holds; a value replaced by an empty string alone would be ambiguous, since an empty value is legal, so the flag makes it explicit.

Renaming `sites deployments promote` to `sites promote` follows the scope's wording and matches `sites rollback`, which already sits at the top level; `functions` has `functions deployments activate` and `functions rollback`, so the asymmetry is noted, but promote is the verb people use for sites.

The RECOMMEND items decided here: confirm dialogs on promote and roll back (runner up: none, as functions do; a site's production is what visitors see, so one extra click is worth it); domains shown per site by filtering the project's domain list in the browser (runner up: a `site` query parameter on `domain.list`; the list is capped at 20 per project by default, so no server change is needed); the build log reader moved to `src/lib/build-log/` and shared (runner up: a copy for sites; one reader keeps the retry and line cap rules equal); a tar for the inline files (runner up: a zip; the Next.js source path already reads tars).

### Cross check (a second model's read)

A read only pass on another model found these, and the spec now answers each:

- **Agents deploying Next.js code.** A Next.js site's code runs with the project's secrets, so an agent that deploys it reads them. Functions already settle this: a function deploy or activation by an agent needs the `admin` scope (`InvokeRules.IsAgentUnderRules`). Sites take the same rule for Next.js deploys, promotes and rollbacks; a static site, whose code runs only in browsers and whose env is public at `/__orvano/env.js`, needs only `sites.write`. This is what "directly, like functions" means once the secrets are counted.
- **What "env withheld" promises.** It covers the answers Orvano builds (management answers, tools, resources, events, audit rows, errors), not what a tenant's own code prints or serves. The spec says so, and names the static env file and the `sites` log stream as known limits.
- **The env refusal's code.** `agent.approval_required`'s MCP hint suggests the admin scope, which does not help here, so `site.create` answers a new `site.env_people_only` instead.
- **The inline cap.** It caps the JSON body, exactly as `function.deploy`'s does, instead of a decoded size, so one number means one thing; `/mcp`'s own 1 MiB cap is named in the tool description.
- **No scratch file.** The tar is built in memory (5 MiB at most), so no new disk path, sweep rule or allow list entry is needed; the inline packer moves to `Orvano.Infrastructure/Archives/` and both modules share it.
- **A stronger digest.** A domain count misses one domain swapped for another, so the digest takes the sorted domain IDs and the GitHub link's repository ID.
- Smaller gaps: the failure reason words, the short ID rule for `created_by`, the deploy status lines, the dry run and idempotency of `site.deploy`, the `fallback` refusal on Next.js, the shared `isFailingDomain` rule, reading every domain page before filtering, and rendering tenant addresses as links only for `http` and `https`.
- Considered and kept: letting agents use `site_deployment.create` with a base64 field. A multipart upload cannot be an MCP tool's input, and its body would still meet `/mcp`'s cap, so the separate JSON operation stays.
