# Review, claude/cloudflare-deploy-00401a, 2026-12-30

**Reviewed by**: claude-sonnet-5-6 (author model not given)
**Scope**: the committed diff, branch vs origin/main (spec 0103: two scripts and their shared module, the Website workflow, the Install link job, tests and docs)
**Verdict**: Changes requested

## Summary

GitHub Actions now publishes the docs site and moves `get.orvano.dev`. The work is careful: I found no way for a token to leak and no way for the link to move to a lower version by itself. `cloudflare-test.sh` passes (254), `release-test.sh` passes (711), and `install-link.py check 0.3.0-beta.1` passes against the real address. The one open point before merge is whether the narrow website token can make the first API call at all.

## Major

### 🟠 The website token may be refused at the upload session (not proven either way), `.github/scripts/website-deploy.py:145`, `RELEASING.md:97`
**Problem**: Step 16 and AC-12 give the token only *Individual Workers: Editor*. In Cloudflare's OpenAPI schema, `deployments`, `versions/{id}` and `PATCH versions/latest` list `Individual Workers Editor`, but `POST /workers/scripts/{name}/assets-upload-session` lists only `Workers Admin` and `Workers Scripts Write`. The product docs (Workers roles and permissions) say an Editor of one Worker can run `wrangler deploy` and `versions upload`, which use that call. So the two Cloudflare sources disagree. Public issues cloudflare-docs 35789 and 36117 ask exactly this and have no answer.
**How checked**: downloaded `github.com/cloudflare/api-schemas` `openapi.json` and read `x-api-token-group` for every Workers path; read the roles page. The fake server accepts any "website" token, so no test can show it.
**Why it matters**: if it is refused, every `Website` run on `main` is red (403) after setup, and the only fix is an account wide token, which breaks AC-12 and the threat model row.
**Suggested fix**: before merge, make the token and send one `assets-upload-session` request with a one file manifest (it publishes nothing). Record the result in the spec. If refused, decide on the fallback and update step 16, AC-12 and B17.

## Minor

### 🟡 No test for two parts of AC-3, `.github/scripts/website-deploy.py:104` and `:109`
Mutation run on a copy: removing the content type from the file hash, and removing `CONFIG` from the digest, both still give 254 passed. The spec's critical scenarios name "one content type". Add a case that changes a table entry or the routing settings and expects `deployed`.

### 🟡 The token job runs scripts from main's tip, not from the workflow's own commit, `.github/workflows/website.yml:89`
The spec says `deploy` "checks out the workflow's own commit". With `ref: main`, a commit whose CI is still running or red supplies the script that reads the token, and that script can differ from the one the run started with. Check out `github.sha` for the scripts (with full history, `origin/main` is still there), or change the spec. The test at the end of `cloudflare-test.sh` pins `ref: main` twice.

### 🟡 `unchanged` leaves the recorded commit old, `.github/scripts/website-deploy.py:129`
A newer commit with the same build does not move the record. If the newest commit later drops out of the green list (its CI is being rerun), a run can pick a middle commit, which is newer than the record, and publish content that `main` has already reverted. Rare. Either accept it in the spec or record the newer commit.

### 🟡 `INSTALL_LINK_SKIP` holds one version, `RELEASING.md:265`
"The variable may stay" is safe for one bad release only. With two bad releases, replacing the value lets a rerun of the first one's jobs move the link from the last good release to it. Allow a list, or say to check for a rerun before replacing it.

### 🟡 The step 16 check can read as failed on a good setup, `RELEASING.md:99`
The site was published by hand, so only main's tip may replace it. If the tip's CI is running or red, the manual run says the version was not published, is green, and skips `Check the live site`. Say "when main's latest CI run is green".

## Nits
- ⚪ `.github/scripts/cloudflare_api.py:98`, `http.client.IncompleteRead` is not an `OSError`, so a cut answer ends in a traceback with no retry (no token in it); same in `website-deploy.py:272`.
- ⚪ `.github/scripts/cloudflare-test.sh`, the 403 branch is not pinned: changing `(401, 403)` to `401` keeps all tests green.

## Checked and found right
- Token paths: one step per workflow reads the secrets; values go to the scripts through `env`; no redirect is followed with a token; the test address override accepts only `127.0.0.1`; Cloudflare's error text is flattened and masked.
- `workflow_run`: event, conclusion, branch and head repository are all checked; nothing checks out what the event names; the artifact is only read as data and links are refused.
- The `Release tags` ruleset (active, `v*` create, update, delete) supports "only admins create tags". `website` and `install-link` environments do not exist yet, as the spec expects.
- Cloudflare shapes against the schema and docs: upload session, 202 and 201 bucket uploads, `versions/latest?deploy=true` with `_headers` as a module, annotation limits 1000 and 100, first deployment is active, rule PATCH.
- Live site today: `/*` headers as expected, 307 for `/docs`, 301 for `www`, no injected `cdn-cgi` or email obfuscation on the pages with addresses.
- CI on a push to `main` runs every job, so a green tip is not green by skipping.

## Strengths
- Both jobs fail closed: a missing record, a switched off or unknown rule, or a wrong checksum changes nothing.
- The tests read the workflow files for conditions, needs, permissions and secret readers, and the fake refuses wrong shapes and drops omitted rule fields.

## Test coverage
Good for version order, setup states, live check faults and both rule forms. Gaps: AC-3 content type and routing settings; the Cloudflare permission itself can only be proven with a real token.

## After the review

- **Major, the website token**: still open until the first real run, since no token exists before the merge and no session may see it. Cloudflare's permissions page (`workers/authorization/workers/`, changed on 2026-12-21) names `wrangler deploy`, API tokens and *Editor* of that one Worker together, and that command makes the same call, so the narrow token stays the choice. A refusal changes nothing on the site and names the call; `RELEASING.md` step 16 and the spec say what to do then.
- **Minors**: a test for a new content type and one for a new routing setting; the job with the token now runs the scripts of the commit whose CI passed; `INSTALL_LINK_SKIP` takes several versions; step 16 says to wait for a green CI run. The record that `unchanged` does not renew is accepted in the spec.
- **Nits**: a cut answer is asked for again; a test pins the 403.
- **Settled on 2026-12-31**: the first real run published with the narrow website token, so *Editor* of the one Worker is enough for every call.
