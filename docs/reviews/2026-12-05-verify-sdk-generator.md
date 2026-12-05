# Verify, SDK generator (feature 17, spec 0015), 2026-12-05

**Commit**: `b920db1` on `main` (PR orvanohq/orvano#31, merged), checked out clean in a worktree
**Steps**: `docs/specs/0015-sdk-generator/verify.md` (5 UI, 14 Commands, 21 Value sourcing)
**Build approach**: Tracer Bullet (root `AGENTS.md`; the scope row sets no override). So the whole pipe had to be real: contract to generator to committed SDK files to the console's projects page talking to a real host and Postgres.

## /check verify sdk generator · PASS

**All 40 steps met with evidence, all 23 acceptance criteria met, every specced surface built.**

Next: feature 17 is `Alpha`, so `Verify it` was its last box. You may mark it `done` and set spec 0015 to `Accepted`, or keep going. Your call.

Two things you may want to know, neither caused by this feature:
- **`main` is red.** The push run after the merge ([run 47564434690](https://github.com/orvanohq/orvano/actions/runs/47564434690)) failed one test, `SetupTests.Twenty_parallel_claims_make_exactly_one_account` (`SetupTests.cs:165`, expected 19 answers of `409`, got 18). Every SDK step in that same run passed. The test passed here (1306 of 1306). It looks like a flaky auth test: one of 20 parallel claims got a status other than `201` or `409`. Worth a `/debug` of its own.
- **Two steps were proven another way.** The local `docker build ... --target console` could not start, because Docker Hub did not answer from this machine (stuck on "resolve image config"). CI's `Image orvano (amd64 and arm64)` job built the full image on this exact commit and passed, and the final stage copies `/src/console/out` from the `console` stage. The "push the branch" step is proven by the PR's checks, which all passed.

One step wording to fix when you next touch `verify.md`: the grep step (`project.create\|/v1/projects\b`) matches two doc comments in the hand written seam (`sdks/ts/orvano/src/core/transport.ts:9,12` and `sdks/dart/orvano/lib/src/core/transport.dart:26,32`), which use them as examples. They are comments, not string literals, so AC-4 holds. A scan for every management operation ID and path as a quoted literal found none. Searching for the quoted forms would make the step say what it means.

## How it ran

- The tool: `dotnet run --project tools/Orvano.SdkGen` and the built `Orvano.SdkGen.dll`, against the real contract and the fixture.
- A bare environment: `env -i PATH=/usr/local/share/dotnet:/usr/bin:/bin`, with no Node, Dart or pnpm on the path. `generate --check` and `--fixture --check` both printed `The SDKs are current.`
- A fresh Postgres 17 container and the real `orvano` host (`dotnet run --no-build --no-launch-profile`, Production), serving the console build from `console/out`. The instance was claimed with the logged setup token. 205 projects were made through the API, then one more in the console.
- The console was driven in the built in browser, signed in as the admin. A small `fetch` recorder in the page logged each `/v1` call's method, URL, headers and status (the CSRF value masked).
- The console transport and `apiFetch` were also run in Node through `jiti` with a fake `fetch`, to see the header rules for cases the console does not use yet (a caller's key, a dry run).
- Two scripts read `contract/openapi.json` and the fixture contract and compared them with every generated call, in TypeScript and Dart.
- Evidence files are in the session scratchpad under `w/` (not committed).

Suites:
- `dotnet test --solution Orvano.slnx`: 1306 of 1306 passed. `Orvano.SdkGen.Tests` (104, in six classes: reader 28, output 15, naming 14, command 12, catalogs 10, surface wall 6) and `Orvano.ArchitectureTests` (98) passed again when run alone.
- `pnpm --filter orvano --filter @orvano/management typecheck` and `test`: clean, 12 and 5 tests passed.
- `dart analyze --fatal-infos`: no issues. `dart test`: 16 passed. Dart 3.13.7.
- `pnpm --filter @orvano/console build` then `test:e2e`: 203 passed.
- `pnpm exec prettier --check console website sdks/ts`: clean. `dart format --set-exit-if-changed` on the hand written Dart files: 0 changed.

## Spec conformance

| AC | Verdict | Evidence |
|---|---|---|
| AC-1 | met ✅ | `generate` writes the five targets (27 files) and needs only .NET: the bare environment run with no Node, Dart or pnpm passed both checks (`c2b.out`) |
| AC-2 | met ✅ | Two runs in a row printed only `unchanged` and left `git status` empty (`c1.out`). All 51 generated files (real and fixture) were deleted and written again from nothing, and `git status` stayed empty, so the bytes match. Every file starts with the exact header line, has no BOM, no CR, no trailing spaces, and ends with exactly one `\n`. No host name, user path, time stamp or version string in any file (`c1b.out`) |
| AC-3 | met ✅ | `--check` → `The SDKs are current.`, exit 0. A changed `summary` on `project.get` → `sdks/ts/management/src/generated/services/project.ts is out of date (first difference at line 95).`, then the `Run:` line, exit 1, and nothing written (only the contract showed in `git status`). A fixture drift ends with `-- generate --fixture` (`c3.out`, `c16.out`). CI runs both steps right after the contract check (`ci.yml:40-43`), and they passed on the PR and on `main` |
| AC-4 | met ✅ | No management operation ID or path (34 operations, 20 paths) appears as a quoted literal under `sdks/ts/orvano` or `sdks/dart/orvano` (`c4.out`). `SurfaceWallTests` (6) passed, including the planted call. The cross check put each of the 38 operations only in its surface's target |
| AC-5 | met ✅ | All 74 TypeScript calls: class is `<Group>Service`, `<Group>ServerService` or `<Group>DryRun`, method is the hint's `method` in camelCase, nothing renamed (`vs1.out`). `NamingTests` (14) cover the collisions, reserved words and the `dryRun` name |
| AC-6 | met ✅ | Removing the three `@ts-expect-error` lines in `management.test.ts` makes `typecheck` fail with TS2554 (missing options), TS2345 (`{}` lacks `project`) and TS2353 (`idempotencyKey` on a dry run) (`c8b.out`). Signatures read: path IDs, then body, then params, then options |
| AC-7 | met ✅ | Dart tests: named parameters by wire name, null left out, clear flags send `null`, a value with its clear flag throws `ArgumentError` before any request (`c9b.out`). Generated `widget.update` shows the checks |
| AC-8 | met ✅ | `listAll` exists for each cursor list, walks with `walkPages`, and the tests show it stops at a null cursor and passes a page error on, in both languages. Live: the audit log walked `/v1/projects?limit=200` then `?limit=200&cursor=…` and stopped |
| AC-9 | met ✅ | Every dry run call is in a `<Group>DryRun` class with `dryRun: true` and `idempotent: false` (74 of 74). A dry run `delete` answers `DryRunResult<null>` in TypeScript and `DryRunResult<void>` in Dart. The `@ts-expect-error` line proves no `idempotencyKey` on a dry run |
| AC-10 | met ✅ | `ProjectBody` → `Project`, `project.list` answers `Page<Project>`, `ProjectId` is `` `prj_${string}` `` from the pattern `^prj_…`. Dart model tests: `fromJson` reads every type and ignores an unknown field |
| AC-11 | met ✅ | `AuditActorType \| (string & {})` on a response field. Dart enums have `unknown('')`, and the test shows an unknown value reads as `unknown` and cannot be sent. `WidgetListColor` is the Dart enum for `color` of `widget.list`, sent as `color.value`; TypeScript has the closed `"red" \| "light_blue"` |
| AC-12 | met ✅ | All 10 error files (5 real, 5 fixture, both languages) hold exactly the declared codes of their surfaces plus every code no operation declares (24 real, 2 fixture), no more, no less (`vs3.out`). All 56 doc comments in the management file equal their `errors.yaml` title. Method docs hold summary, role and codes, and `api_key.create` has "Shows a secret once. Do not log or store the answer." |
| AC-13 | met ✅ | 74 TypeScript and 16 Dart calls checked against the contract for operation, method, path, `authenticated`, `projectScope`, `idempotent`, `dryRun`, `secretResponse`, the project field and the operation headers: 0 problems (`vs1.out`, `vsd.out`). No fixed header in any generated `headers`. Imports are only the seam and the target's own files (`vs2.out`). Live: every projects call carried no `Orvano-Project` and no `Orvano-Dry-Run` |
| AC-14 | met ✅ | `ReaderTests` (28) passed: each refused construct, each hint mismatch, the unknown error code, every problem listed with file and pointer, nothing written |
| AC-15 | met ✅ | `CatalogTests` (10) passed: versions, duplicates, missing fields, refused payload keywords, a property named like a keyword, no event code in any target |
| AC-16 | met ✅ | A headerless `stray.ts` in an owned folder → `... is not a generated file. Move it out of sdks/ts/orvano/src/generated/client/.`, exit 1, file kept. A headed `old.ts` → `--check` says `is no longer generated.` and exits 1, then `generate` prints `removed`. The same in a Dart subfolder and the fixture folder. A headed file outside the owned folders was left alone (`c16.out`) |
| AC-17 | met ✅ | Three packages with `"private": true` or `publish_to: none`, an MIT `LICENSE` and a `README.md`. Typecheck and tests pass in both TypeScript packages, analyze and tests in Dart. CI runs all four (the web job and the new `dart` job passed on the PR and on `main`) |
| AC-18 | met ✅ | The 12 + 5 TypeScript and 16 Dart fake transport tests cover the path encoding (`part/1 ?` → `part%2F1%20%3F`), the query, the body, the operation header, the flags, the walker, the dry run and, in Dart, the clear flags and `unknown` |
| AC-19 | met ✅ | Live: the list shows 50, `seed-205` to `seed-156`, newest first. Load more sent `GET /v1/projects?cursor=…` and showed 100. Create sent one `POST /v1/projects` with `Idempotency-Key` and `Orvano-Csrf` → `201` and opened the project. A taken name → `409`, the field error "A project already has this name. Names are compared ignoring case." under Name (`aria-invalid`), no page alert. The audit log filter lists all 206 projects. 203 Playwright and axe tests passed. The image: see above |
| AC-20 | met ✅ | `git check-attr eol` → `lf` for generated, fixture output and fixture contract files. `.prettierignore` lists both generated folders. Prettier is clean. CI's `dart format` names the hand written paths only |
| AC-21 | met ✅ | Both projects are under `/tools/` in `Orvano.slnx`. `TreatWarningsAsErrors` is on in `Directory.Build.props`. The build had 0 warnings. `ReferenceRules.cs` holds the tool's rule and `ArchitectureTests` passed |
| AC-22 | met ✅ | The fixture contract reaches all 12 of its operations in the output, `--fixture --check` is current, and the fixture output is compiled by the same typecheck and `dart analyze` |
| AC-23 | met ✅ | The README covers running it, targets, naming and type rules, and changing a template. `contract/README.md` and `CONTRIBUTING.md` give `generate` right after `contract export`. Amendments are in the design spec, specs 0001 and 0007, and scope features 21 and 22 |

Value sourcing: 21 of 21 met, by the two contract cross check scripts and the reads above. The idempotency key row was run on the real console code: a caller's key is kept (`caller-key-1`), a fresh UUID is made otherwise, and a dry run sends none even when a key is passed. `PUT` and a non `/v1/` path are refused (`idem.out`).

Specced surfaces: the tool, its tests, the fixture contract, the three packages with their seams, the console transport, the CI steps and job, `.gitattributes`, `.prettierignore`, `lint-staged`, the root format scripts and the Dockerfile copies are all present. Missing: none. Not applied: none.

## For /check review

- The console still makes its own `Idempotency-Key` for every non GET call with no caller key. That is the spec's choice, but no console test proves a caller's key is kept, since no console caller passes one yet. Feature 21 may want a test.
