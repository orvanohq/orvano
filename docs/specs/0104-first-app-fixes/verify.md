# Verify: First app fixes · spec 0104

Five runs back these steps.

- **G** (guide): the whole first app guide with no terminal, against a real server on a fresh Postgres, once with the published CLI `0.3.0-beta.1` and once with the native CLI of this change.
- **P** (prompt): the native CLI in a real pseudo terminal, answered by a script.
- **C** (Compose): `deploy/smoke-test.sh`, the images of this change behind the shipped Caddyfile. It runs in CI's Compose smoke test: on the machine of the other runs, Docker could not download what the Caddy image needs.
- **T** (tests): the CLI's unit and integration tests, the server's integration tests on Postgres 17, the docs site's own tests.
- **S** (suite): `contract export --check`, `Orvano.SdkGen -- generate --check`, `beta-texts.py --check`, `release-test.sh`, the architecture tests.

Verified 2026-12-30. A box that is still open names who can close it.

## The CLI asks, or stops

- [x] `orvano db migrate up` with no terminal → the plan, exit `8`, "Run orvano db migrate up --yes", and the file is still pending → AC-1 (G, T)
- [x] The published `0.3.0-beta.1` applies the same file without asking, which is the finding → AC-1 (G)
- [x] `--reason "Tidy up"` and a drop → the hint repeats the reason, quoted for the shell, and names the drop → AC-1, AC-2 (G)
- [x] `--yes` alone and `--confirm` alone stop on a drop; both together apply it → AC-2 (T)
- [x] In a terminal: the plan, then the name, then the question; `n` applies nothing. With `--json` the plan shows as well, in `up` and `apply` → AC-2, AC-4 (P, T)
- [x] An agent token needs `--yes` as well, and its drop then waits for a person (exit `10`) → AC-1 (T)
- [x] `orvano apply` stops the same way for a plan that only adds, and runs with `--yes` → AC-3 (G, T)
- [x] Nothing pending, nothing to apply and `--dry-run` need no `--yes` → AC-3 (G, T)
- [x] The list of files that ask is compared with the source → AC-3a (T)

## The plan in plain words

- [x] Tables, columns, rules, indexes and drops read as the spec's table says, in `up`, its dry run, `plan` and `apply` → AC-4 (G, P, T)
- [x] An escape code, a line break and a direction mark show as `\uXXXX`, from a file's names and from a refusal that repeats them, and the hint quotes them for Unix and for Windows → AC-5 (T)
- [x] `--json`: one object on stderr with `error.plan`, `changes` and `closed_tables` → AC-6 (G, T)
- [x] A table with no rules is named before and after the run, in `up` and `apply` → AC-7 (G, T)

## The server

- [x] `/` with `Accept: text/html` → `302` `/console/`, `no-store`, `Vary: Accept`; with `*/*`, JSON, no `Accept`, `q=0` or another method → `404` `route.not_found` → AC-8 (T, and `curl` against G's server)
- [x] A site, a preview, an unknown site name and a custom domain never answer the redirect → AC-9 (T)
- [x] A first start on an empty Postgres logs no Error in Orvano and no `ERROR` in Postgres; without the fix the same test fails → AC-10 (T)
- [x] A start that stopped after the empty history table begins again; the refusals of `MigrationPath` hold → AC-10 (T)
- [ ] Through Caddy on Compose: the plain address of the instance, a site and a custom domain, and a first start with no error in either log → AC-8, AC-9, AC-10 (C, in the pull request's CI)

## The docs

- [x] Every command of the guide works on both versions, and the types file equals the sample → AC-11 (G)
- [x] `orvano login` with no terminal prints the address, the code and "10 minutes" on both versions, and opens no browser → AC-11 (G)
- [x] `npx tsc` passes on the guide's program and names `titel` when it is misspelled, on TypeScript 7.1.2 by hand and on the workspace's version in CI → AC-12 (G, T)
- [x] The pages build, every link and search query holds, axe finds nothing, and only *Breaking changes* names another version → AC-13 (T, S)
- [x] The contract, the SDKs and the migrations are unchanged (S)

## After the merge

- [ ] `/docs/start/first-app/` and `/docs/operate/compatibility/#breaking-changes` show the new text on the live site → AC-11, AC-13 (the maintainer, once the `Website` run is green)
- [ ] After the next release, a new server's plain address opens the console and its first start is quiet → AC-8, AC-10 (the maintainer)
