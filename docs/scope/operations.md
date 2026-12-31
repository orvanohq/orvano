# Scope: Operations & release

Shipping and running Orvano: the release pipeline, install, upgrades, backups, the security review, and the gates that close Phase 1 and Phase 3. Part of the [Orvano scope](index.md).

## M3 (Phase 1: Foundation)

### 40. Release pipeline · done
Tagged releases that a fresh server can pull. The private alpha needs it.
**Done when:** a tagged release builds the `orvano` and `orvano-executor` images for x64 and arm64 and pushes them to the registry with SemVer tags; prerelease SDK packages publish from the same workflow; a fresh server can pull and run a tagged release.
Spec [0029](../specs/0029-release-pipeline/index.md) · code in `.github/workflows/release.yml`, `.github/scripts/release-*.sh`
- [x] Design it (spec): `/architect release pipeline`
- [x] Build it: `/develop release pipeline`
  - [x] The release scripts: version and tag rules, the gate, stamping, the deploy bundle and their tests, the Dart package fixes, `0.3.0-dev` (AC-1 to AC-3, AC-8, AC-12, AC-17, AC-20)
  - [x] The workflow's dry run path: tag check, candidate images, CLI for six platforms, SDK packages, collected files (AC-4, AC-6, AC-15, AC-18)
  - [x] The tag path: smoke test pull mode on both processors, approval, promotion, npm and pub.dev publishing, the GitHub Release, the fresh server check (AC-5, AC-7 to AC-11, AC-13, AC-14)
  - [x] The CI release check, the docs page, SDK install lines and `RELEASING.md` (AC-16, AC-19)
- [x] Verify it: `/check verify release pipeline`

### 41. Gate: private alpha · done
The gate that closes Phase 1: a todo app on a fresh server.
**Done when:** on a fresh server, a tagged release comes up with Compose; a todo app with sign in, one table with owner permissions and typed models runs against it through the SDKs; an agent adds a column through MCP; the known gaps are written down.
Spec [0040](../specs/0040-private-alpha-gate/index.md) · code in `tools/alpha-gate/`, `examples/next/`
- [x] Design it (spec): `/architect private alpha gate`
- [x] Build it: `/develop private alpha gate`
  - [x] The sample's migration file, `@gate` tests and owner isolation test (AC-8, AC-9)
  - [x] The gate runner, the MCP client and `server-up.sh` / `local.sh` (AC-3 to AC-7, AC-10 to AC-13)
  - [x] The local proof run with an agent run, and its report (AC-12, AC-13, AC-15)
  - [x] The known gaps page and the release runbook line (AC-14)
  - [x] The live run on a wiped server with `v0.3.0-alpha.4`, its agent run and the live report (AC-1, AC-2, AC-15): `docs/reviews/2026-12-28-gate-private-alpha-live.md`
- [x] Verify it: `/check verify private alpha gate`

## M10 (Phase 3: Launch)

### 93. Install script & server init · done · Beta
One command from a bare server to a running Orvano.
**Done when:** the install script and `orvano server init` check Docker, ask for the domain, admin email and SMTP, write the Compose file and `.env` with generated secrets to `/opt/orvano`, and start the stack on a clean server with 2 vCPU and 4 GB; running under Coolify or Dokploy is documented.
Spec [0089](../specs/0089-install-script-server-init/index.md). Decided: the script is a release asset behind a `get.orvano.dev` redirect, checked by SHA-256 now (signatures in feature 98); glibc Linux, tested on Ubuntu 24.04 and Debian 12; Docker installed from Docker's apt repository only after a yes; `orvano server init` claims the instance and saves SMTP (optional) through the Docker network.
- [x] Design it (spec): `/architect install script & server init`
- [x] Build it: `/develop install script & server init`
  - [x] `orvano server init`: checks, the folder and `.env`, start and health wait, claim, SMTP, HTTPS check, rerun and redaction (AC-7 to AC-17)
  - [x] `deploy/install.sh`: checks, version, verified download, Docker install, hand over (AC-1 to AC-5)
  - [x] The harness on Ubuntu and Debian and its CI job (AC-18, AC-19)
  - [x] Release stamping, docs and the Coolify and Dokploy page with the Traefik check (AC-6, AC-20, AC-21)
- [x] Verify it: `/check verify install script & server init`
- [x] Test it: `/test install script & server init`

### 94. Setup check · done · Beta
The first run page that tells the admin what is working and what still needs a fix.
**Done when:** the console checks domain DNS, HTTPS, the function runner, database and backups, the admin account, SMTP, wildcard DNS for sites and the optional GitHub connection; each shows as passed, needs attention or optional with the fix beside it, matching the `SetupCheck` mockup.
Spec [0091](../specs/0091-setup-check/index.md). Decided: shown right after claim, then from Instance settings, the palette and a Projects notice; admins only; checks run live with a short in memory cache, nothing stored; the database row passes with a backup note until feature 96; the domain and HTTPS checks prove themselves with a keyed self probe at the addresses the public resolvers return.
- [x] Design it (spec): `/architect setup check`
- [x] Build it: `/develop setup check`
  - [x] The read, its run and cache, the database check, contract, SDKs and CLI (AC-1 to AC-4, AC-13, AC-23)
  - [x] The console page, the claim redirect, the fixes, Instance settings, palette and Projects notice (AC-17 to AC-22)
  - [x] The module checks: admin, function runner, SMTP probe, GitHub (AC-12, AC-14 to AC-16)
  - [x] The host checks: `DomainDns` addresses, the self probe and its route, domain, HTTPS and wildcard (AC-5 to AC-11)
  - [x] The docs page (AC-24)
- [x] Verify it: `/check verify setup check`
- [x] Test it: `/test setup check`

### 95. Upgrades & update notice · done · Beta
Safe upgrades with a way back.
**Done when:** `orvano server upgrade` takes a backup, pulls new images, runs platform migrations and restarts; rollback (restore that backup and pin the previous tag) is tested; the console shows when an update exists; `orvano server status` reports health.
Spec [0095](../specs/0095-upgrades-update-notice/index.md). Decided: the CLI on the server runs the upgrade to its own version with the images' own commands (`instance status`, `instance migrate`, spec 0092's backup and restore), `orvano` stopped from before a `pre_upgrade` backup by the old image until the new version starts; a failed migration rolls back on its own; `server rollback` restores that backup and pins the old tag (no down migrations); the migration path rule refuses a database a version does not fully know, at upgrade, startup and restore; the update check reads GitHub's public releases list once a day with nothing about the server sent, can be turned off, and shows to admins in Instance settings and a Projects notice.
- [x] Design it (spec): `/architect upgrades & update notice`
- [x] Build it: `/develop upgrades & update notice`
  - [x] The thread: `ReleaseVersion`, `MigrationPath` with the startup refusal and fingerprints, `pre_upgrade`, `instance status` and `instance migrate`, `server upgrade`'s happy path (AC-6 to AC-10, AC-12, AC-15)
  - [x] Refusals, failures, the automatic rollback, `server rollback`, resume and `server status` (AC-11, AC-13, AC-14, AC-16 to AC-18)
  - [x] The update check, `update.get_status`, contract, SDKs, CLI and Compose (AC-1 to AC-3, AC-19)
  - [x] The console: Updates section, Projects notice, palette, `pre_upgrade` label (AC-4, AC-5)
  - [x] The upgrade proof and its CI job, docs, errors, secrets sweep (AC-20 to AC-23)
- [x] Verify it: `/check verify upgrades & update notice`
- [x] Test it: `/test upgrades & update notice`

### 96. Backups & restore · done · Beta
Nightly backups for the instance and for each project database, and a restore that is proven to work.
**Done when:** a nightly backup of Postgres and local files goes to a local folder or S3 and is kept 7 days by default; `orvano server backup|restore` and `orvano db backup|restore` work; a restore onto a fresh server brings back a working instance; the console shows backup status and offers restore.
Spec [0092](../specs/0092-backups-restore/index.md). Decided: no master key in a backup (restore needs the same key in `.env`); every file encrypted under a data key wrapped by the master key; full copies nightly to `/opt/orvano/backups` or a bucket of its own, 7 days; a project restore is rows only with the same schema, online, admins only; an instance restore only from the server (`orvano server restore`), the console shows the command; every restore backs up first; function and Next.js images rebuild after a restore.
- [x] Design it (spec): `/architect backups & restore`
- [x] Build it: `/develop backups & restore`
  - [x] The engine: module, schema, `PgTools` in the image, encryption, local target, the fence and lock, nightly job, events (AC-1 to AC-6, AC-8)
  - [x] Reads, Back up now, setup check, Instance settings section and palette (AC-9, AC-19, AC-20, AC-22)
  - [x] The instance restore: image commands, `orvano server backup|backups|restore`, Compose and init, the restore proof job, image rebuild (AC-14 to AC-16, AC-18, AC-23, AC-24)
  - [x] Project backups and rows restore: S3 target, fingerprint, restore job, MCP tools, `orvano db backup|restore`, Database Backups tab (AC-10 to AC-13, AC-17, AC-21)
  - [x] Retention, cleanup, docs, pinned lists and secrets sweep (AC-7, AC-25, AC-26)
- [x] Verify it: `/check verify backups & restore`
- [x] Test it: `/test backups & restore`

### 97. Metrics & tracing export · done
Optional monitoring outputs for people who run their own dashboards.
**Done when:** an optional Prometheus `/metrics` endpoint and an optional OpenTelemetry export (off by default) work and carry project and request id.
Spec [0093](../specs/0093-metrics-tracing-export/index.md). Decided: `/metrics` on a separate port (`9464`) that Caddy never forwards to, picked by the socket's local port; OTLP through the existing `OTEL_EXPORTER_OTLP_*` switch for `orvano` (traces, metrics, logs) and the executor (traces, metrics); the project ID on the request metric (switchable, cardinality capped), spans and logs, the request ID on spans and logs only; spans allowlisted, logs through `CredentialPatterns` plus an email pattern.
- [x] Design it (spec): `/architect metrics & tracing export`
- [x] Build it: `/develop metrics & tracing export`
  - [x] The metrics port: settings, the second address, the scrape and its wall, on a real Kestrel test host (AC-1 to AC-4)
  - [x] Project and request ID on spans, metrics and logs, the project label switch and the cardinality limit (AC-5 to AC-7)
  - [x] The OTLP settings, the scrubbers and the leak tests (AC-8 to AC-13)
  - [x] Compose, the smoke test with a local collector, and the docs page (AC-14, AC-15)
- [x] Verify it: `/check verify metrics & tracing export`

### 98. Supply chain hardening · in-progress
Proof that what people pull is what was built.
**Done when:** images are signed and ship with SBOMs; packages publish with provenance; dependency update automation is on.
Spec [0096](../specs/0096-supply-chain-hardening/index.md) · code in `.github/workflows/release.yml`, `.github/scripts/release-images.sh`, `.github/scripts/release-attest.sh`, `.github/dependabot.yml`, `.github/scripts/check-dco.sh`, `website/src/content/docs/docs/operate/verify-a-release.mdx`. Decided: cosign keyless signatures on the promoted image digests in `Publish`, with BuildKit's SBOM (pinned scanner) and `mode=max` provenance inside the signed index; `actions/attest` for the release files plus a Sigstore bundle asset; npm provenance; pub.dev and nuget.org have none to give (said plainly); the dry run proves the image path on a registry on the runner with a throwaway key; Dependabot with weekly groups and a cooldown; a DCO exception only for verified Dependabot commits. CLI code signing for macOS and Windows is deferred (needs paid certificates and secrets).
- [x] Design it (spec): `/architect supply chain hardening`
- [x] Build it: `/develop supply chain hardening`
  - [x] The image path: `release-images.sh`, attestations in `images`, the dry run on a runner registry, promote and sign in `Publish` (AC-1 to AC-4, AC-8, AC-9)
  - [x] The release files and npm: `actions/attest`, the bundle asset, `--provenance`, the fresh server verification (AC-5 to AC-7)
  - [x] Pins, Dependabot and the DCO exception (AC-10 to AC-12)
  - [x] The docs page, `RELEASING.md` and the `AGENTS.md` lines (AC-13, AC-14)
- [ ] Verify it: `/check verify supply chain hardening` (local checks and the pull request's release dry run pass, see `verify.md`; what remains is the first real tag, `Publish`, `Fresh server check` and the docs page's commands by hand once, and a look at the first weekly Dependabot version updates)

### 99. Security review & threat model · done · Beta
A written threat model and a review of every security critical area against it, before strangers run this on their servers.
**Done when:** the threat model covers auth, tenant isolation, RLS, the function sandbox, agent tokens and the approval queue, cookies and uploaded files; each area is reviewed against it; every high finding is fixed and has a test.
Spec [0097](../specs/0097-security-review-threat-model/index.md) · code in `docs/security/threat-model.md`, `website/src/content/docs/docs/operate/security.mdx`, `SECURITY.md`, `server/tests/Orvano.ArchitectureTests/ThreatModelDriftTests.cs`. Decided: STRIDE per trust boundary (B1 to B20) with an asset register and attacker levels; severity Critical, High, Medium, Low, where a high finding crosses a project, an account, the sandbox, a role or a secret; every high fixed here with a test that fails first; unfixed findings carry no exploit detail.
- [x] Design it (spec): `/architect security review & threat model`
- [x] Build it: `/develop security review & threat model`
  - [x] The threat model and its drift test (AC-1, AC-2, AC-3)
  - [x] Review and fix auth, the API surfaces, tenant SQL and agents (B3 to B7, B10) (AC-3 to AC-6, AC-10)
  - [x] Review and fix function calls, the sandbox, builds, sites, realtime and storage (B8, B9, B11 to B13, B15) (AC-3 to AC-6, AC-10)
  - [x] Review and fix the edge, outbound, backups, the release, email, logs and secrets (B1, B2, B14, B16 to B20) (AC-3 to AC-6, AC-10)
  - [x] The public security page and `SECURITY.md` (AC-7, AC-8, AC-9)
- [x] Verify it: `/check verify security review & threat model`
- [x] Test it: `/test security review & threat model`

**Follow ups from spec 0097** (medium and low findings, by the invariant each weakens; the spec's *Findings* has the rest):
- [x] SR-03 (Medium): one caller's refused credentials never limit another caller
- [x] SR-04 (Medium): a project's SQL console touches only that project
- [x] SR-05 (Medium): a tenant URL never reaches the server itself
- [x] SR-06 (Medium): per address limits count each client on its own
- [ ] SR-07 (Medium): a build never uses more than its caps
- [x] SR-08 (Medium): one project cannot starve another's transforms
- [x] SR-12 (Low): a revoked agent's approval never runs
- [x] SR-13 (Low): console sign in resists guessing from any angle
- [x] SR-14 (Low): one caller never sees another's stored answer
- [x] SR-17 (Low): a channel answers like its REST twin
- [x] SR-19 (Low): one list of denied ranges
- [x] SR-20 (Low): two independent checks on every container create
- [x] SR-21 (Low): the shipped stack runs least privilege on pinned images
- [x] SR-22 (Low): only Caddy may set a forwarded address
- [x] SR-23 (Low): every value a delivery acts on is signed
- [x] SR-24 (Low): no known advisory in any dependency
- [x] SR-26 (Low): an agent never lets in a person the project's own sign up rules would refuse

### 105. Security follow-ups · done · Beta
Every open finding of the security review fixed before strangers run Orvano.
**Done when:** each open finding of spec 0097 is fixed with a test that failed before it, or with a check in the smoke test or `release-test.sh`; the threat model matches; what cannot be fully fixed is narrowed and listed.
Spec [0101](../specs/0101-security-follow-ups/index.md) · code in `server/src/Orvano.Executor/Guard/`, `server/src/Orvano.Infrastructure/Api/`, `server/src/Orvano.Infrastructure/Outbound/OwnAddresses.cs`, `deploy/compose.yaml`, `cli/Orvano.Cli/Commands/Server/ServerIpv6.cs`. SR-07 stays open for its rest.
- [x] Design it (spec): `/architect security follow-ups`
- [x] Build it: `/develop security follow-ups`
  - [x] Limits, addresses, approvals and the database (AC-1, AC-2, AC-7 to AC-9, AC-14, AC-15)
  - [x] Outbound, fairness and access (AC-3, AC-6, AC-10, AC-11, AC-17)
  - [x] The sandbox: `docker-guard` and the build disk (AC-5, AC-12)
  - [x] The shipped stack and the dependencies (AC-4, AC-13, AC-16)
  - [x] The threat model, the findings and the docs (AC-18)
- [x] Verify it: `/check verify security follow-ups`
- [x] Test it: `/test security follow-ups`

## M11 (Phase 3: Launch)

### 100. Public beta · in-progress
Early users run Orvano on their own servers and tell you what breaks.
**Done when:** early users run tagged beta releases; there is one clear place for feedback and bugs; an SDK to API compatibility table is published; blocking issues are fixed.
Spec [0102](../specs/0102-public-beta/index.md) · code in `.github/scripts/release-freeze.sh`, `.github/scripts/release-ready.sh`, `.github/scripts/beta-texts.py`, `.github/ISSUE_TEMPLATE/`, `tools/alpha-gate/`, `cli/Orvano.Cli/Commands/Server/ServerStack.cs`, `RELEASING.md`. Decided: GitHub Issues with forms is the one place for feedback; one version number for the server, the CLI and every SDK, and any beta may break anything but your data; migrations that shipped in a beta are frozen by a check; the alpha gate, now with a Flutter step, runs on every release after `Publish`; the texts turn with one script once the release is really out; first version `0.3.0-beta.1`, after a rehearsal `0.3.0-alpha.4`.
- [x] Design it (spec): `/architect public beta`
- [x] Build it: `/develop public beta`
  - [x] The path a stranger takes: the full `.env` in the fresh server check, `compose.override.yaml` in every `orvano server` command, the routing addresses, the guard's allowed images, the local gate (AC-8 to AC-12)
  - [x] The gate on every release with its Flutter step, and the readiness check (AC-14, AC-15, AC-19)
  - [x] Frozen migrations: the check, the rule and stable fingerprints (AC-5 to AC-7)
  - [x] Feedback and versions: the forms, the links, the compatibility page, the known gaps (AC-1 to AC-4, AC-13)
  - [x] The texts, the switch script and the beta runbook (AC-16 to AC-18)
- [x] Verify it: `/check verify public beta`, everything that can run before a merge; the open boxes in [verify.md](../specs/0102-public-beta/verify.md) need GitHub or a tag
- [ ] Release it (the maintainer, `RELEASING.md`, *The first public beta*): the rehearsal `v0.3.0-alpha.4` (out on 2026-12-28), the docs site with `get.orvano.dev`, the gate on a fresh server, `v0.3.0-beta.1` (out on 2026-12-30), the text switch and the docs site again (both done on 2026-12-30); trying it as a stranger and saying it is out are left

### 106. Cloudflare deploys · in-progress · Beta
The docs site and the install link follow `main` and each release without a step in the Cloudflare dashboard.
**Done when:** a merge to `main` with green CI publishes `orvano.dev`; a release that passed its checks moves `get.orvano.dev`; each uses its own narrow token, which only the maintainer creates; both are checked from the outside afterwards.
Spec [0103](../specs/0103-cloudflare-deploys/index.md) · code in `.github/workflows/website.yml`, `.github/workflows/release.yml`, `.github/scripts/website-deploy.py`, `.github/scripts/install-link.py`
- [x] Design it (spec): `/architect cloudflare deploys`
- [x] Build it: `/develop cloudflare deploys`
  - [x] The site goes out: pick the commit, deploy, check from the outside (AC-1 to AC-6)
  - [x] The link moves after a release's checks (AC-7 to AC-11)
  - [x] Tokens, tests, the runbook and the threat model (AC-12 to AC-17)
- [x] Verify it: `/check verify cloudflare deploys`, everything that can run without the tokens; the open boxes in [verify.md](../specs/0103-cloudflare-deploys/verify.md) need them
- [x] Test it: `/test cloudflare deploys` (`.github/scripts/cloudflare-test.sh`)
- [ ] Turn it on (the maintainer): the two tokens, environments and secrets of `RELEASING.md`, then the merge. Done on 2026-12-31, and the first run published the site. Left: `Check the live site` green with the charset rules, and the first release that moves the link

### 107. First app fixes · in-progress · Beta
What a newcomer's coding agent stumbled over in the first app guide, fixed before the public beta is announced.
**Done when:** no CLI run changes a project without a yes and the plan says in plain words what changes; the guide is true on the newest beta and the next one and checks its types; the server's plain address sends a browser to the console; a first start logs no error.
Spec [0104](../specs/0104-first-app-fixes/index.md) · code in `cli/Orvano.Cli/Commands/Db/`, `cli/Orvano.Cli/Commands/Config/`, `server/src/Orvano.Host/ConsoleFiles/`, `server/src/Orvano.Infrastructure/Database/`, `website/src/content/docs/docs/start/first-app.mdx`
- [x] Design it (spec): `/architect first app fixes`
- [x] Build it: `/develop first app fixes`
  - [x] The CLI asks or stops, and shows the plan in words (AC-1 to AC-7)
  - [x] The plain address and the first start (AC-8 to AC-10)
  - [x] The guide, the CLI pages, the skills and the templates (AC-11 to AC-13)
- [ ] Verify it: `/check verify first app fixes`
- [ ] Release it (the maintainer): the next beta, whose notes carry the *Breaking changes* entry

### 108. Console address · in-progress · Beta
An operator can give the console a host of its own, while the main address stays what apps call.
**Done when:** one setting adds the console's address to a new or a running server and takes it out again, with no change to the API address; people sign in only on the console's; every link uses the address its reader needs; both layouts work through Caddy; the docs say how.
Spec [0105](../specs/0105-console-address/index.md) · code in `server/src/Orvano.Infrastructure/Api/`, `server/src/Orvano.Host/ConsoleFiles/`, `cli/Orvano.Cli/Commands/Server/`, `deploy/`, `console/src/shell/`, `website/src/content/docs/docs/operate/console-address.mdx`
- [x] Design it (spec): `/architect console address`
- [x] Build it: `/develop console address`
  - [x] The server: the setting, the two hosts, sign in and the links (AC-1 to AC-14)
  - [x] Caddy, Compose and the installer (AC-15 to AC-17)
  - [x] The console screens and the docs (AC-13, AC-18)
- [ ] Verify it: `/check verify console address`
- [ ] Release it (the maintainer): the next beta

### 101. Gate: v1.0 release · needs a decision
The gate that closes Phase 3: the public self hosted release.
**Done when:** the agent build test passes with a site deploy included; install, upgrade from the last beta, backup and restore pass on a fresh server; the docs cover every v1 feature; the 1.0.0 images and packages are published with release notes.
**From spec 0007:** add a breaking change check on `contract/` before the v1.0 freeze.
- [ ] Design it (spec): `/architect v1.0 release gate`

## Deferred
- **External pen test**: an outside security test, planned before a cloud launch
- **Kubernetes and Helm**: a deployment target for larger teams
- **Hosted cloud**: a managed Orvano from the same images
- **Candidate image cleanup**: remove old `sha-` candidate tags from GHCR (from spec 0029)
