# Verify: Sites console and agent tools · spec 0090

These steps run a real Orvano: the SDK test server (`dotnet run --project tools/Orvano.SdkTestServer -- --out <file>`, needs Docker), started from a shell that sets `Console__RootPath` to the absolute path of a fresh `console/out` (`pnpm --filter @orvano/console build`), so the same host serves the console. Read `url`, `project` and `cli_token` from the out file.

In every step, `M` means `curl -s "$url<path>" -H "Authorization: Bearer $cli_token" -H "Orvano-Project: $project"` (the CLI token acts as the admin on `management` operations). `T <tool> <args>` means a `tools/call` on `POST $url/mcp` with an agent token issued through `M POST /v1/agent_tokens` with the scopes `sites.read` and `sites.write`. A site address is `curl -s "$url/" -H "Host: <label>.sites.localhost:<port>"`. For the console, invite an admin with `M POST /v1/invitations` (`send_email: false`), accept the invite with a password you generate, and sign in at `$url/console/sign-in/`.

## Commands

- [x] `tools/list` with the agent token lists the ten site tools: `create_site`, `delete_site`, `deploy_site`, `get_deployment_status`, `get_site`, `get_site_build_logs`, `list_site_deployments`, `list_sites`, `promote_site_deployment`, `rollback_site` → AC-15
- [x] `T create_site {"name":"launch"}` makes the site with `env_withheld: true`; `T deploy_site` with `index.html` and an empty `.nojekyll`, `fallback` and `promote: true` answers a `ready` deployment on production made by the agent; the site host answers it, a deep path falls back to `index.html` → AC-15, AC-16
- [x] `T deploy_site` with a base64 file and no promote answers a second `ready` deployment, production unchanged; `T get_deployment_status` reads it → AC-15, AC-16
- [x] `T promote_site_deployment` moves production to it (the host answers v2); `T rollback_site` moves it back (the host answers v1) → AC-15
- [x] `T deploy_site` with `../x`, the same path twice, and bad base64 each answers `site_deployment.archive_invalid` and stores nothing; the path and base64 refusals name the item (`files[0].path`, `files[0].content`), the duplicate says "the same path twice" without the item → AC-16 (see the note below)
- [x] `T deploy_site` with `dry_run: true` answers `dry_run` with the would be deployment, and the deployment count stays 2 → AC-16
- [x] After `M PATCH /v1/sites/launch` sets `env_production.API_TOKEN`, a person reads the value; `T get_site` and `T list_sites` carry the name with an empty value and `env_withheld: true`, and the value is nowhere in the answers; `T create_site` with env values answers `site.env_people_only`; the agent's own `PATCH /v1/sites/launch` answers `403` `auth.forbidden` → AC-19
- [x] `T delete_site` answers `pending_approval`; the approval reads `site_delete`, "Delete site launch", the deployment line and the live warning → AC-17
- [x] A custom domain pointed at the site after the request, then Approve in the console: the card shows "voided (target_changed) and nothing ran", Recent decisions lists it as Voided → AC-17
- [x] `T delete_site` again: the card names "1 custom domain is detached"; Approve and apply in the console deletes the site (the Sites list shows No sites yet), its host answers `404`, the domain's target is `null`, and the `site.deleted` audit row is the person's (`account`) and names the approval → AC-17
- [x] The server's whole log holds no env value → AC-19
- [x] `orvano sites promote clicheck <deployment>` (the CLI with `ORVANO_URL`, `ORVANO_TOKEN`, `ORVANO_PROJECT`) moves production to that deployment → AC-20
- [x] Console on the real API: the Sites landing lists the agent's site with its production address and the top bar counts the pending approval; the site page shows the header (framework, production link, short ID with the full ID), the tabs, Deploy, and the deployments with Production, Previous, Promote, the agent as maker and sizes → AC-1, AC-3, AC-5
- [x] Console on the real API: the Domains page lists the domain as Pending verification, Not serving, Site launch, Not checked yet; `?domain=` opens the sheet with the TXT name and value and the routing record → AC-12
- [x] Console on the real API: the Environment tab shows a person the name and the value, with autocomplete and spellcheck off on both → AC-9
- [ ] Not run by hand (needs the executor and a Next.js build): a Next.js deploy with production when ready, followed in the log sheet; `console/tests/sites.spec.ts` covers it with mocks → AC-4, AC-7
- [ ] Not run by hand (needs a GitHub stand in): the GitHub tab, Deploy now and its follow until the deployment shows; `console/tests/sites.spec.ts` covers it → AC-10
- [ ] Not run by hand (needs a failing domain, which takes the 72 hour grace): the Overview's failing domains link lands on `?filter=failing`; `console/tests/overview.spec.ts` covers it → AC-13

Ran on 2026-12-15 against the SDK test server with the console served by the same host; every result above was seen in the answers, the site host, the console in a browser and the server log.

Note: the duplicate path refusal says "the archive holds the same path twice" without naming the item. AC-16 asks for the item named; the shared `SourcePaths` check finds duplicates after the walk, so it does not know the index. A small follow up, not a safety gap: nothing is stored either way.

## Covered by tests, not by hand

- Every agent mark (allowed with the scope, `auth.scope_required` without, `auth.forbidden` on the people only operations), the inline deploy's caps, encodings and the MCP request cap, env withholding in every answer, events and audit rows, and the site delete approval (changed, gone and approved): `SiteAgentTests` → AC-15 to AC-17, AC-19, AC-22
- Contract, pinned operation counts, CSRF and agent lists, MCP tool lists: `ContractDocumentTests`, `ContractCatalogTests`, `AgentTokenScenarioTests`, `McpConventionTests`, `McpUnitTests`, `ReaderTests` and `ContractCases` → AC-21
- The console: `console/tests/sites.spec.ts` (24 tests) and `sites-a11y.spec.ts` (14, axe in both themes on every page, tab, sheet and dialog), `overview.spec.ts`, `approvals.spec.ts` and the palette catalog loop → AC-1 to AC-14, AC-18
- The docs: `website/tests/docs.spec.ts` (the sidebar and the command palette table against `actions.ts`), the sample compile and `SkillPackTests` for the skill → AC-23
