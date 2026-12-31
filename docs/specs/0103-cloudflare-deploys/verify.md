# Verify: Cloudflare deploys · spec 0103

Four runs back these steps.

- **T** (tests): `.github/scripts/cloudflare-test.sh`, against a local server that plays Cloudflare, the live site and GitHub's release files.
- **R** (real build): the built docs site (493 files) deployed to that server, then checked.
- **L** (live, read only): the two `check` commands against `orvano.dev` and `get.orvano.dev`. They need no token and change nothing.
- **S** (suite): `.github/scripts/release-test.sh`, `ThreatModelDriftTests`, `actionlint`, `shellcheck`.

Verified 2026-12-30. No call was made to Cloudflare's API, because the tokens did not exist yet. A box that is still open names who can close it.

## The site

- [x] With a red tip, an old run started again, a side branch and GitHub's list a moment behind, the newest green commit of `main` is picked → AC-1 (T)
- [x] The workflow starts only for a green push run of this repository's `main` or by hand on `main`, and takes nothing else from the event → AC-1 (T, `actionlint`)
- [x] An older commit after a newer one, and a commit behind the tip over a version made by hand, change nothing and say why → AC-2 (T, R)
- [x] The same build again sends nothing; one changed byte, content type, header rule or routing setting is deployed, with only the changed file uploaded → AC-3 (T, R)
- [x] The real build goes out in under a second to the local server; the only writes are the file list, the files and the new version → AC-4 (T, R)
- [x] Markdown, text, pages and style sheets answer with `charset=utf-8` → AC-5 (T)
- [x] The check of the real build passes on all 494 addresses, waits for old copies to go, and names each of eight planted faults → AC-6 (T, R)
- [x] Against the live site the check reaches every address with no block, and finds what it should before the first deploy: the charsets that are owed, and the pages whose generated class names depend on the folder they were built in. Status codes, the security headers, the 404 page, the last slash and `www` are right → AC-6 (L)
- [ ] After the merge with the token in place, run `Website` on `main` → `Publish what changed` says `deployed`, `Check the live site` is green, and `curl -sI https://orvano.dev/llms.txt` says `text/plain; charset=utf-8` → AC-4, AC-5, AC-6 (the maintainer; the first real call to Cloudflare)

## The install link

- [x] The job needs `Publish`, `Fresh server check` and `Gate app`, a real tag and a version that moves the CLI channels → AC-7 (T)
- [x] A wrong checksum, another release's script or a release that is not out changes nothing → AC-8 (T)
- [x] Both forms of the rule move with only the version changed; no rule, two rules, a switched off rule or another target change nothing; a ruleset that changed elsewhere fails → AC-9 (T)
- [x] `beta.10` after `beta.9`, stable after beta, and never down; a version in `INSTALL_LINK_SKIP` is left alone → AC-10 (T)
- [x] `.github/scripts/install-link.py check 0.3.0-beta.1` → "serves the install script of 0.3.0-beta.1" → AC-11 (T, L)
- [ ] On the next release, `Install link` moves the rule and its check is green → AC-7 to AC-11 (the maintainer; the first real call to Cloudflare)

## Tokens and words

- [ ] The two tokens and environments are made as `RELEASING.md`, one time setup, steps 14 and 16 say, and `release-ready.sh all` has no `later:` line about them → AC-12 (the maintainer). On 2026-12-31 both environments have their rules (`website`: branch `main`; `install-link`: tag `v*`) and `website` has its two secrets; the two secrets of `install-link` are still missing
- [x] One step per workflow reads the secrets, its job installs nothing, and a token goes to no other host, follows no redirect and reaches no output → AC-13 (T, S)
- [x] No secret: green with a warning that names the step. Half of them or a refused token: red, and says which → AC-14 (T)
- [x] `release-ready.sh all` on the real repository says `later:` for both environments and `ready`; one that is open to other branches or tags is refused → AC-15 (S, and run by hand)
- [x] The CI job `Release scripts and workflow lint` has a step that runs the tests → AC-16
- [x] B17 has its three new rows and every script it names exists → AC-17 (S)
