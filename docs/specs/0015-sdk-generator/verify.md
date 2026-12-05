# Verify: SDK generator · spec 0015 · updated 2026-12-05
_Steps derived from spec 0015 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

## UI / manual
- [ ] Sign in to the console, open Projects → the list loads 50 at a time, newest first, and "Load more" fetches the next page with `?cursor=` → AC-19
- [ ] Create a project from the New project dialog → one `POST /v1/projects` with `Idempotency-Key` and `Orvano-Csrf`, the new project opens → AC-19
- [ ] Create a project with a taken name → the field error about the name shows, no page error → AC-19
- [ ] Open the audit log with more than 200 projects (or a small `limit` in a test build) → rows name their project; the walk calls `/v1/projects?limit=200` page after page until `next_cursor` is null → AC-8, AC-19
- [ ] In the browser network panel, the projects calls send `Orvano-Project` only when a project applies and never an `Orvano-Dry-Run` header → AC-13, AC-19

## Commands
- [ ] `dotnet run --project tools/Orvano.SdkGen -- generate` twice on a clean checkout → the second run prints only `unchanged` lines; `git status` shows no change → AC-1, AC-2
- [ ] `dotnet run --project tools/Orvano.SdkGen -- generate --check` and the same with `--fixture` → `The SDKs are current.`, exit 0 → AC-3, AC-22
- [ ] Change one `summary` in `contract/openapi.json`, run `generate --check` → exit 1, names the file and the first line that differs, ends with the `Run:` hint; revert → AC-3
- [ ] Add a file without the header to `sdks/ts/orvano/src/generated/client/`, run `generate` → exit 1, `is not a generated file`, the file is still there; delete it → AC-16
- [ ] Add a headed stray file to an owned folder, run `generate --check` then `generate` → reported as `no longer generated`, then removed → AC-16
- [ ] `grep -rn "project.create\|/v1/projects\b" sdks/ts/orvano sdks/dart/orvano` → no match (no management ID or path in a published package) → AC-4
- [ ] `dotnet test --solution Orvano.slnx` → `Orvano.SdkGen.Tests` and `Orvano.ArchitectureTests` pass (reader refusals, catalog checks, naming collisions, surface wall, reference rule) → AC-4, AC-5, AC-14, AC-15, AC-21
- [ ] `pnpm --filter orvano --filter @orvano/management typecheck` and `test` → clean; the `@ts-expect-error` lines prove a missing `project` fails to compile → AC-6, AC-17, AC-18
- [ ] In `sdks/dart/orvano`: `dart pub get && dart analyze --fatal-infos && dart test` → no issues, all tests pass (clear flags, `ArgumentError`, `unknown` enum, walker, dry run) → AC-7, AC-11, AC-17, AC-18
- [ ] `pnpm exec prettier --check console website sdks/ts` → clean, and `git check-attr eol sdks/ts/orvano/src/generated/client/models.ts` → `lf` → AC-20
- [ ] `pnpm --filter @orvano/console build && pnpm --filter @orvano/console test:e2e` → every Playwright and axe test passes with no test file changed → AC-19
- [ ] `docker build -f deploy/orvano.Dockerfile --target console .` → builds → AC-19
- [ ] Read `tools/Orvano.SdkGen/README.md`, `contract/README.md` and `CONTRIBUTING.md` → each names `generate` after `contract export` → AC-23
- [ ] Push the branch → the CI `.NET` job runs both SDK check steps, the web job covers `sdks/ts`, and the new `dart` job passes → AC-3, AC-17, AC-20

## Value sourcing
- [ ] `ApiCall.operation`, `method`, `path`: in `sdks/ts/management/src/generated/services/project.ts`, `get` uses `"project.get"`, `GET` and `` `/v1/projects/${encodeURIComponent(projectId)}` `` → matches the contract path and operationId
- [ ] Path IDs: the fixture test `a nested path encodes every ID in order` passes with `part/1 ?` → `part%2F1%20%3F`
- [ ] `query`: the fixture list test sends only set values; Dart turns `DateTime` into ISO UTC and `bool` into `"false"`
- [ ] `headers`: `gauge.read` sends `Orvano-Gauge-Token` always and `X-Trace` only when set; no fixed parameter (`Idempotency-Key`, `Orvano-Dry-Run`, `Orvano-Csrf`, `Orvano-Project`) appears in any generated `headers`
- [ ] Error codes: `sdks/ts/orvano/src/generated/client/errors.ts` holds exactly the client operations' codes plus the codes no operation declares
- [ ] `project` option type: management options use `ProjectId` (`` `prj_${string}` ``)
- [ ] `body`: a PATCH with nothing set sends `{}` in TypeScript; a Dart PATCH builds the map from named parameters by wire name
- [ ] `authenticated`: `false` exactly for operations with `security: []` (the fixture `gauge.read`; the real `setup`, `invitation.preview`, `contract` and session create calls)
- [ ] `projectScope`: `required` for `Project`, `optional` for `ProjectOptional`, else `none` (fixture `gizmo.list`, `gadget.get`, `widget.create`)
- [ ] `project`: present only in management calls, taken from `options.project`
- [ ] `idempotent`: equals the hint `idempotency_key`, and is `false` on every dry run method
- [ ] Idempotency key: the console sends the caller's key when given (`apiFetch` keeps it) and makes one otherwise; none on a dry run
- [ ] `dryRun`: `true` only in `<Group>DryRun` classes
- [ ] `secretResponse`: `true` exactly where the hint `secret_response` is true (such as `api_key.create`, `api_key.roll` and the fixture `gadget.reveal`), with the warning line in the doc comment
- [ ] Answer type: `Page<Project>` for `project.list`, `void`/`null` for a `204` (fixture `widget.delete`)
- [ ] Which target holds a method, service and method names, walker: compare `operationId`, `surface`, `group`, `method`, `pagination` of three operations with the generated class, method and `<method>All`
- [ ] Doc text and error code titles: a method comment holds `summary`, `description`, role or scope and codes; each code's comment is its `errors.yaml` title
- [ ] TypeScript ID prefix: `ProjectId` comes from the schema `pattern` `^prj_…`
- [ ] Dart inline enum name: `WidgetListColor` for `color` of `widget.list`
- [ ] Output folder and seam import: each target writes only its folder and imports the seam from the path in the target table
- [ ] Tool versions: `pnpm-lock.yaml` pins `typescript` and `@types/node`; `pubspec.yaml` pins `lints` 6.1.0 and `test` 1.33.0; CI pins `setup-dart` by commit with Dart `3.13`

## Acceptance-criteria coverage
- AC-1, AC-2 … generate twice · AC-3 … check steps and CI · AC-4 … grep and surface wall tests · AC-5 … naming tests · AC-6 … typecheck type test · AC-7 … Dart tests · AC-8 … walker tests and audit log · AC-9 … dry run tests · AC-10, AC-11 … Dart and TypeScript model tests, value sourcing · AC-12 … error file rows · AC-13 … network panel and value sourcing · AC-14, AC-15 … reader and catalog tests · AC-16 … owned folder steps · AC-17 … package commands and CI · AC-18 … fake transport tests · AC-19 … console steps, e2e, image · AC-20 … prettier and eol · AC-21 … architecture tests · AC-22 … fixture check · AC-23 … docs read
