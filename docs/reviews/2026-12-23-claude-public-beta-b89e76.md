# Review, claude/public-beta-b89e76, 2026-12-23

**Reviewed by**: claude-sonnet-5-6 (author on another model)
**Scope**: 110 files at the start, branch vs main (merge base `c6fc6e4a`). Commits `297f3159` and `732daee6` arrived during the review.
**Verdict**: Changes requested, all fixed on the branch

## Summary

The branch prepares the first public beta: feedback forms, a compatibility page, frozen migrations, the compose override in `orvano server`, a pull allow list in `docker-guard`, the gate on every release, the text switch and the runbook. The code is careful and well tested. The main problems are in the written procedure: two runbook steps cannot work as written, and one of them looks like a success while doing nothing.

## Major (fixed)

### 🟠 `orvano server upgrade` alone does not move a server (confirmed), `RELEASING.md` (first beta step 5, *After a bad release* step 4), `.github/scripts/release-notes.sh:23`
**Problem**: The command upgrades to the CLI's own version (`ServerUpgrade.Target`). On a server whose CLI is still the old release it answers that the server already runs that version and exits 0. All three texts give the command alone.
**Why it matters**: The maintainer believes the alpha to beta upgrade was tried when nothing ran. Users following the release notes, or the bad release advice, stay on the old or bad version.
**Suggested fix**: In all three places give the CLI update first (`install.sh ... --no-init`, as `operate/upgrades.mdx` does). In step 5 use the release asset's `install.sh`, because `get.orvano.dev` moves only in step 6.

### 🟠 The live run step mixes two installs that exclude each other (confirmed), `RELEASING.md` (first beta step 4), `tools/alpha-gate/README.md` (*The live run*)
**Problem**: Step 4 says to run the gate on a fresh server installed with `install.sh`, then `orvano server backup` and `status` on it. `install.sh` runs `server init`, which claims the instance, and the gate's preflight refuses a claimed server. The linked README installs with `server-up.sh` instead, which leaves no CLI and no `/opt/orvano`.
**Why it matters**: The maintainer cannot do the step as written, and step 5 then has no proper `server init` folder to upgrade.
**Suggested fix**: Name two servers (or two phases with a reset between): the gate with `server-up.sh`, then `install.sh` for backup, status, the phone test and the later upgrade.

## Minor (fixed)

### 🟡 Naming a beta under *Breaking changes* fails CI (confirmed), `.github/scripts/beta-texts.py` (`problems`)
**Problem**: `--check` rejects every release number other than the current one in `website/src`. A `### 0.3.0-beta.2` entry on the compatibility page fails `release-test.sh`, both when written in the breaking pull request and after later switches.
**Why it matters**: The process `RELEASING.md` describes for a later beta turns the job red.
**Suggested fix**: Exempt the *Breaking changes* section of that page from the number scan, and test it.

### 🟡 An override that fits only the new files can strand the automatic rollback (likely), `cli/Orvano.Cli/Commands/Server/ServerUpgrade.cs:192`
**Problem**: The upgrade checks the override against the new `compose.yaml` only, and the `override_invalid` hint asks the owner to change it to fit the new version. `UpgradeRun.RollBackAsync` then runs the old files with that override, unchecked. `ServerRollback` checks this; the automatic path does not.
**Why it matters**: A failed migration plus such an edit leaves the server stopped with a rollback failure.
**Suggested fix**: Check the override against both the old and the new files before anything stops.

### 🟡 An override that pins `orvano`'s image makes an upgrade report success on the old version (likely), `cli/Orvano.Cli/Commands/Server/ServerStack.cs:52`
**Problem**: The override now also applies to the staged run and the final `up`. A literal `image:` tag on an Orvano service wins over the new files, and the health wait does not compare versions.
**Suggested fix**: Refuse (`override_invalid`) when the merged config resolves an Orvano image other than the target's, or compare the running tag after the start.

## Nits (fixed)
- ⚪ `ServerUpgrade.cs:117`, the hint names `compose.override.yaml`; with an existing `compose.override.yml` the new file is ignored. Name `folder.OverridePath` when there is one.
- ⚪ `.github/scripts/release-freeze.sh`, every frozen tag is compared, including newer ones, so "Re-run all jobs" of an older tag fails in *Check the tag* once a later beta added a migration (likely).
- ⚪ `.github/workflows/release.yml` (*Gate app (dry run)*), `local.sh`'s stdout goes to `server-up.txt` and is never shown on failure.
- ⚪ `website/src/content/docs/docs/operate/compatibility.mdx`, it presents `@orvano/cli` and `Orvano.Sdk` as published; neither is on its registry yet, and the README links the page today.

## Strengths
- The guard's pull check is exact string match on one `fromImage`, built from the same settings and code as the executor's list, with refusal cases for tag, registry, digest and the split `tag` form.
- The migration freeze is small, fails closed without tags, and is tested on a throwaway repo; `fingerprints.json` is now checked both ways.
- The release jobs read no secret, mask the setup token before use and upload named files only.

## Test coverage
Good. `release-test.sh` passed on a clone at `cb42feef` (705 passed), and again after an offline text switch there (682 passed). `release-freeze.sh`, `beta-texts.py --check` and `release-ready.sh all` behaved as expected (the last names the setup still open). I ran no .NET, Docker or Playwright suite. Untested: the two override cases above and a *Breaking changes* entry under `--check`.
