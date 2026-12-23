# Verify: public beta · spec 0102

Four runs back these steps.

- **G** (gate): `tools/alpha-gate/local.sh up` on this checkout, then `gate.ts run --require-flutter`: the shipped Compose files, images, CLI and packages, driven like a user.
- **U** (upgrade): `deploy/upgrade-test.sh` in a Linux container, with an owner's `compose.override.yaml` in the server folder.
- **M** (smoke): `deploy/smoke-test.sh`.
- **S** (suite): the named tests or script.

Verified 2026-12-23 on Docker (arm64) and Compose v2. A box that is still open names who can close it.

## Feedback

- [x] Open Instance settings as a viewer → a *Feedback* section with one link, and nothing about the server in the link → AC-2 (S, `instance-settings.spec.ts`, and looked at)
- [x] Type "report" in the palette and choose *Report a problem* → a new tab at the issue chooser → AC-2 (S, `palette.spec.ts`)
- [x] Break a page's code → *Something went wrong* with *Report a problem*; a page gone after an upgrade asks for a reload instead → AC-2 (S, `navigation.spec.ts`, and looked at)
- [x] `orvano --help` → its last line is the address; `orvano login --help` does not have it → AC-2
- [x] Every surface names the one address, blank issues are off, and the forms use only GitHub's own labels → AC-1, AC-2 (S, `FeedbackLinkTests`)
- [ ] After the merge, open the issue chooser → two forms, two links, no blank issue → AC-1 (the maintainer; GitHub reads the forms only from `main`)

## Versions

- [x] The table of `/docs/operate/compatibility/` equals the package manifests → AC-3 (S, `DocsCompatibilityTests`)
- [x] `orvano init` writes the exact SDK version, with no `^` → AC-3 (S, `InitCommandTests`, `ProjectTemplatesTests`, and `InitIntegrationTests` against a real server)
- [x] The page holds the promise and a *Breaking changes* section → AC-4

## Frozen migrations

- [x] `.github/scripts/release-freeze.sh` here → "No frozen release yet" → AC-5
- [x] In a scratch repo with a beta tag: a changed hash, a removed migration, a removed schema and an ID that sorts too early each fail, and an unchanged file passes → AC-5 (S, `release-test.sh`)
- [x] A migration the code no longer has fails too, and no fingerprint holds the EF Core version → AC-5, AC-7 (S, `MigrationFingerprintTests`)
- [x] Both `AGENTS.md` files and the upgrades page carry the new rule → AC-6

## What would stop a stranger

- [x] A Compose file with one more required variable makes `release-test.sh` fail → AC-8 (S)
- [x] An upgrade and a rollback with the owner's override → its service keeps running, its own setting stays, and a service that has exited does not fail the upgrade → AC-9 (U)
- [x] An override that the version you run cannot read, or that pins one of Orvano's images, is refused before anything stops → AC-9 (S, `ServerUpgradeCommandTests`; `config --images` tried on the real Compose)
- [x] A broken override is refused before the backup → AC-9 (S, `ServerUpgradeCommandTests`)
- [x] `ORVANO_DOMAIN_ROUTING_ADDRESSES` is in `compose.yaml`, `.env.example` and the settings page → AC-10 (S, `DocsSettingsTests`)
- [x] The guard refuses another image, tag, registry or digest, and a build still gets its runtime image through it → AC-11 (S, `DockerGuardTests` and the whole executor suite, 791 passed; M)
- [x] The local gate starts and passes → AC-12 (G)
- [x] The known gaps page names the missing field descriptions, the unsigned CLI and SR-07's invariant → AC-13

## On every release

- [x] The gate passes all 12 steps, Flutter included → AC-14, AC-15 (G)
- [x] The *Flutter* step without Flutter is skipped with its reason, and fails with `--require-flutter` → AC-15 (S, `flutter.test.ts`, `report.test.ts`)
- [x] `release-ready.sh all` against the real registries → it names the seven missing CLI packages, `NUGET_USER`, the winget values and the `skills-eval` environment, each with its step → AC-19
- [ ] The job *Gate app (dry run)* on the pull request → green → AC-14 (CI)
- [ ] The job *Gate app* on the rehearsal tag → green → AC-14 (the maintainer)

## Texts and the runbook

- [x] `beta-texts.py --check` → every text names `0.3.0-alpha.3` → AC-16, AC-17
- [x] On a copy: an alpha, an older version, a stable version, a release that is not out, a silent or wrong `get.orvano.dev` and a missing text each change nothing; the switch, a second run and the next beta work → AC-17 (S, `release-test.sh`)
- [x] Build the docs from a switched copy and run the whole docs suite → 241 passed, the same as today → AC-17
- [x] `RELEASING.md`, *The first public beta* → every step names its check → AC-18
- [ ] Follow it → AC-18 (the maintainer)
