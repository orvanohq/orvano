# Review, feat/sites-console (server part, spec 0090), 2026-12-15

**Reviewed by**: Sonnet 5.5 subagent (author on another session)
**Scope**: about 40 files (range cb4e8875..d33f2ca2, hand written part), branch vs main
**Verdict**: Approve with nits

## Summary
The change adds agent marks and ten MCP site tools, an inline `site.deploy` on the shared upload core, env withholding for agents, and a `site_delete` approval kind with a shared `SiteDeletion`. The design follows the spec and the repo rules: the delete runs under the site row lock and rechecks a digest of the domains and GitHub link, env values pass through one wire builder, the Next.js admin rule is applied on all four operations, and the baseline `InitialAi` is regenerated with the widened check. No blocker or major found; a few edge cases below.

## Minor
### 🟡 Empty file content is refused, `server/src/Modules/Orvano.Modules.Sites/Deployments/DeploymentEndpoints.cs:~67`
**Problem**: `DeploySiteFile.Content` carries plain `[Required]`; `ValidationFilter` uses `RequiredAttribute.IsValid`, which rejects `""` (other modules write `AllowEmptyStrings = true` for this). A static site with an empty file (`.nojekyll`, an empty stylesheet) cannot be deployed through `deploy_site` and gets a validation error, not `archive_invalid`. I did not run it; the function twin has the same attribute.
**Why it matters**: a valid site cannot be deployed inline; an agent has to drop the file.
**Suggested fix**: `[Required(AllowEmptyStrings = true)]` on `Content` (and decide the same for functions), with a test of an empty file.

### 🟡 Agent refusal for Next.js comes after the body is bound, `DeploymentEndpoints.cs` (`UploadAsync`)
**Problem**: AC-15 says the `agent.approval_required` refusal comes "before it reads a body". For `site.deploy` the JSON body (up to `MaxInlineMb`) is read and bound before the handler runs; only the multipart route honors this. The refusal also follows the site lookup, so an unknown site answers 404 first.
**Why it matters**: low; a refused agent costs up to 5 MiB of read. The spec wording is slightly off from what is built.
**Suggested fix**: amend the spec wording (JSON body is read by stage 9 as for `function.deploy`), or accept.

### 🟡 Entry cap can refuse a valid 1000 file deploy, `DeploymentEndpoints.cs` (`InlineInput.PrepareAsync`)
**Problem**: `WriteTarAsync` is given `Max(Uploads.MaxFiles, Builds.MaxSourceEntries)` and counts folder entries too; if an operator sets `Sites:Uploads:MaxFiles` and `MaxSourceEntries` low, a deploy under 1000 files with many folders fails with a tar level message rather than the SiteArchive limit message.
**Why it matters**: only a confusing error under unusual settings.
**Suggested fix**: none needed beyond a test; optional.

### 🟡 Tests do not cover a gone site settling on `site.deleted` or people refused on approve, `server/tests/Orvano.IntegrationTests/SiteAgentTests.cs`
**Problem**: AC-22 lists "a gone site settles on `site.deleted`" and "people refused". The test file covers request, preview lines, dry run, void by promote and by domain move, approval run, and a person calling `request_delete` (403). I saw no test where a site is deleted directly while an approval is pending (settles via `AiApprovalsConsumer`), nor a `site.update`/`site_github_link` check for agents beyond `site.update`, `site.delete` and `domain.create`.
**Suggested fix**: add the direct-delete settle case (and the 404 pending case for a missing target) in `SiteAgentTests`.

## Nits
- ⚪ `SiteDeletion.cs` `CheckAsync`: reads the site, domains and link without locks (fine, the run rechecks under lock); a short comment saying so exists, good.
- ⚪ `SiteAgents.NextJsChangeRefused` error text says "Deploying to a Next.js site" for `site.deploy` but the spec text is "Deploying or moving a Next.js site"; align if the docs quote the spec string.
- ⚪ `InlineFiles.WriteTarAsync`: mode `FolderMode` for executable files is inherited, but the name reads oddly; a `ExecutableMode` constant would be clearer.

## Strengths
- One `ToWire(forAgent)` is the single exit of env values; every `Site` answer path (create, list, get, update, promote, rollback) passes it, and the test also checks events and audit rows for the secret.
- `SiteDeleteApprovalTarget` takes the site row `FOR UPDATE`, then the domains `FOR UPDATE`, then compares the digest, and voids with `target_changed`; a missing site answers 404 and stays pending, as spec 0061/0067 define.
- Shared `InlineFiles` moved to Infrastructure with the Functions module delegating, so both deploys use the same path rules; the upload core is one function for multipart and JSON, with the in memory tar only after the upload gate slot.
- `InitialAi` regenerated (check constraint, snapshot) and `ApprovalKinds`, `IsDelete`, lifecycle consumer all updated together.

## Test coverage
Integration tests exercise the agent happy path through `/mcp` for static and Next.js, refusals (path, base64, duplicate, empty list, over cap, fallback), env withheld and create refusal including dry run, the admin rule on four operations plus scope and forbidden cases, and the approval request, preview, void and run. Gaps are listed in the minor above. Contract, pinned list and docs pages were skimmed only; I did not run tests.
