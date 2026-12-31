# 0104. First app fixes: ask before a change, say what it is, and a calm first hour

**Date**: 2026-12-30
**Status**: In Progress

## Summary

A stranger's coding agent built the first app from the public docs in under four minutes, so the product holds up. What it stumbled over was trust: a migration ran without anybody saying yes, the question named files and not changes, a claim about types was not checked by the guide's own steps, the server's plain address answered raw JSON, and a healthy first start logged errors. This spec fixes those eight findings before the beta is announced. The API contract and the database schema do not change.

## Requirements

**User stories**:
- As a person whose coding agent runs commands with no terminal, I want nothing in my project to change until somebody said yes, so that I can trust the agent with the CLI.
- As a newcomer, I want to read in plain words what a migration will do and who will be able to see the table afterwards, so that I do not have to know the file format.
- As someone who just installed Orvano, I want the address and the log to look like a working server.

**Acceptance criteria**:

*The CLI asks, or stops*
- **AC-1**: `orvano db migrate up` with pending files and no `--yes` applies nothing when it is not interactive (spec 0031, AC-9: no terminal, `CI`, `--no-input`). It runs the check, prints the plan of AC-4 on stderr, and exits `8` `cli.confirmation_required`. The hint is the exact command to run: the command with `--yes`, and with the `--url`, `--project`, `--database`, `--reason` that were given and one `--confirm <name>` per drop. One builder (`Rerun`) makes that command for every refusal, also one in the middle of a run, and quotes each value for the shell: single quotes on Unix, and on Windows double quotes, which PowerShell and cmd.exe both take. A character that cannot be shown (a line break in a reason) or that a Windows shell acts on inside quotes is spelled out as `\uXXXX`, so give such a reason again yourself. When `apply --plan` stops in the middle, the saved plan no longer fits, so the hint is `orvano plan` first and the command without `--plan`. The same holds for an agent token.
- **AC-2**: A drop needs `--confirm <name>` and `--yes` when it is not interactive. Each alone exits `8` and changes nothing. In a terminal nothing changes: names are typed or passed, then the question, which `--yes` skips. The plan is shown before the first question. Both commands always print it, on stderr; `--json` hides it unless a question follows.
- **AC-3**: `orvano apply` follows the same rule: not interactive and no `--yes`, a plan that would change anything itself (a change this caller makes, an approval request or a pending migration file) prints and exits `8`. A plan with nothing to do, or only changes left for a person, ends as before. Its hint also repeats `--set-secrets`, `--deploy` and `--plan <file>` when they were given. Nothing pending or nothing to apply needs no `--yes`, and `--dry-run` never does: its exit code says nothing about a missing `--yes`, so its text does when the CLI cannot ask.
- **AC-3a**: No other command that asks runs on without an answer. A test lists every file that asks, with the flag that answers and what happens without it, so a new one is noticed. A question for a value that has a default (the names `orvano server init` can work out) is input, not a confirmation, and goes on with the default.

*The plan in plain words*
- **AC-4**: The plan names the project and the database, then each file with one line per operation: `+` adds, `~` changes, `-` removes (*Plan lines*). A drop of a table or a column says that it deletes data, and a last line repeats every name that does. Rules read as people: anyone, signed out visitors, signed in users, the row's owner, users with a label, one user, nobody. The server's warnings stand below. `--dry-run` prints the same lines before its SQL, and `orvano plan` and `apply` print them under each migration file.
- **AC-5**: Text from a migration file cannot write to the terminal: every control character, line or paragraph separator and invisible format character is shown as `\uXXXX`, and a value in a change line or a question over 80 characters is cut with `…`. SQL, warnings, errors and the hint are escaped the same way but never cut.
- **AC-6**: With `--json`, `pending[]` of `db migrate up --dry-run` and `migrations.pending[]` of a plan gain `changes`, the same lines as `{sign, text}` (the text exactly as shown); `db migrate up --dry-run` also gains `database`. An error of AC-1 to AC-3 with `--json` stays one object on stderr and carries the plan as `error.plan`: for `up` the dry run's document with `dry_run: false`, for `apply` the plan document. No other error has the field, also not a refusal in the middle of a run, whose plan no longer holds.
- **AC-7**: A table that this run creates and leaves with no rules is named: "notes has no rules, so it is closed. Your app's users and visitors get 404 db.table_not_found, as if it did not exist; only a server key and the project's members reach it. Add a set_rules operation to open it." The plan, the dry run and the result of `up` say it; the JSON has `closed_tables`: names in the dry run, the result and `error.plan` of `up`, and `migrations.closed_tables` as `[{database, table}]` in a plan document. `apply` says it again after it ran the files; a run that stops partway said it in the plan. The server's `404` does not change.

*The server*
- **AC-8**: `GET` and `HEAD` `/` on the instance's own address answer `302` to `/console/` (a relative `Location`, `Cache-Control: no-store`, `Vary: Accept`) when the `Accept` header names `text/html` with a quality above 0. Every other request to `/` (no `Accept`, `*/*`, JSON, another method) answers exactly what it did: `404` or its present status with `route.not_found`.
- **AC-9**: A site host, a preview host, a custom domain, a function domain and a request marked `Orvano-Custom-Domain` never answer that redirect. It needs no Caddy change, so it works the same behind Coolify and Dokploy.
- **AC-10**: The first start on an empty database logs no line at Error or above, and Postgres logs no `ERROR` for it. A start on a database that has its tables, the refusals of `MigrationPath` and a migration that really fails (still logged and fatal) behave as before.

*The docs*
- **AC-11**: The first app guide is right for the CLI and server of `0.3.0-beta.1` and of the next release, and its commands work on both. It says that every project starts with the database `default` and links to [Several databases]; that signing in needs a person to approve a code, and how a coding agent does it; Homebrew first for a Mac, the others beside it; what the rules do when they are left out; and that a command run with no terminal needs `--dry-run` first and then `--yes`.
- **AC-12**: The guide, the TypeScript SDK page and the typed queries page say that Node does not check types, and the guide has a step that does: `typescript` and `@types/node`, a `tsconfig.json`, `npx tsc`. The `tsconfig.json` is a sample file and CI compiles the guide's program with exactly that file. The two packages carry no version, so the step is tried by hand on the newest TypeScript and in CI on the workspace's. A test in `website/scripts/` proves that a misspelled column fails.
- **AC-13**: `/docs/operate/compatibility/` lists the change of AC-1 to AC-3 under *Breaking changes* with what to do, which works before the upgrade too. The CLI pages, `skills/` and `templates/` show the form with `--yes` wherever a script or an agent runs it.

## Decision

**Chosen option**: without somebody to answer, both commands stop and name `--yes`; the plan is written by the CLI from the operations; the plain address redirects only a browser; and the history table is made before EF Core asks for it.

**Implementation skills**: `optimizing-ef-core-queries` is not needed; `dotnet-aot-compat` rules hold (no reflection JSON).

## Feature design

### Plan lines

`MigrationChanges` (`cli/Orvano.Cli/Commands/Db/`) turns operations into lines. It reads the operations the check answered (with every rule list filled in), and the file's own when the check did not run or answered none. The words follow the console's change lines (spec 0034), with rules in full words.

| Operation | Line |
|---|---|
| `create_table` | `+ Create table notes` |
| `add_column` | `+ Add column notes.done: boolean, optional, default false` (then `unique`, `one of a, b`, `points at authors (on delete: restrict)`, `file in bucket x (on row delete: keep)`) |
| `create_index` | `+ Add index on notes (title), unique` |
| `rename_table`, `rename_column` | `~ Rename table a to b`, `~ Rename column a.x to y` |
| `alter_column` | `~ Change column notes.title: required, no default` |
| `set_rules` | `~ Set who may use notes: read: the row's owner; create: the row's owner; update: nobody; delete: nobody` (an action left out reads `unchanged` when the server did not fill it in) |
| `drop_index` | `- Drop index notes_title_idx` |
| `drop_table`, `drop_column` | `- DROP table old: deletes every row in it`, `- DROP column users.nickname: deletes its value in every row` |
| any other type | `~ <type> on <table>` |

```text
Ready to apply 1 migration file to my-first-app, database default:
  20261222120000_add_notes.json
    + Create table notes
    + Add column notes.title: text, required
    + Add column notes.done: boolean, optional, default false
    ~ Set who may use notes: read: the row's owner; create: the row's owner; update: the row's owner; delete: the row's owner
Run with --dry-run to see the 9 SQL statements.
Apply these migrations? [y/N]
```

Details that decide a line: several people in one rule are joined with commas; a text default stands in double quotes and any other default as its JSON; a column with no `required` reads `optional`; a missing field reads `?`; a project with no name shows its ID. "Deletes data" lists the names that need a confirmation, from the server's check or from the files when no check ran.

A closed table is worked out over all pending files in order: created here, following renames, not dropped, and no `set_rules` left any list with somebody in it.

### The plain address

`MapConsoleFiles` adds one branch before the console's: path exactly `/`, `GET` or `HEAD`, and `Accept` names `text/html`. It sits after the shared pipeline, so every host branch (spec 0076) has left before it, and it is no endpoint, so routing, the contract and the in process MCP pipeline do not know it. A browser always sends `text/html`; `curl`, the SDKs, the CLI and health checks do not.

### The first start

`MigrationRunner` asks Postgres whether the schema's history table is there (`to_regclass`, the question `MigrationPath` already asks), and when it is not, has EF Core create it (`IHistoryRepository.CreateIfNotExistsAsync`) before `MigrateAsync`. EF Core would create the same table a moment later. `MigrationPath` has read the database by then, and an empty history table counts as no history, so a start that stops in between begins again the same way. No log level is lowered.

### What reaches people when

| Change | Reaches people |
|---|---|
| Docs pages | with the merge (spec 0103) |
| CLI, `templates/`, `skills/` in the CLI | with the next release |
| Server, and the docs and skills it serves over MCP | with the next release |

A page that a merge publishes says only what is true on both versions. Where they differ it uses a form both take (`--dry-run`, then `--yes`), a page that describes the new behaviour says in words what the first beta did and links to *Breaking changes*, and only that section names the versions. `beta-texts.py --check` keeps other release numbers out of every other page.

## Build plan

1. The thread: `up` stops without an answer, with the plan in its new words, AC-1, AC-2, AC-4, AC-5.
2. `apply` and `plan` the same, `--json`, closed tables, the list of asking commands, AC-3, AC-3a, AC-6, AC-7.
3. The plain address, AC-8, AC-9. The first start, AC-10.
4. The docs, samples, skills and templates, AC-11 to AC-13.
5. Amendment lines in specs 0003, 0005, 0031, 0075 and 0099.

No migration: the schema does not change, and the ones that shipped in `v0.3.0-beta.1` are frozen (spec 0102).

## Consequences

- A script that ran `orvano db migrate up` or `orvano apply` with no `--yes` stops with exit `8`. That is on purpose, and the fix works on the older version too.
- An agent takes one step more, and the person sees the plan in the agent's output.
- The change lines now exist in the CLI and in the console, in two languages. They are small and tested apart.
- Somebody who opens the plain address learns that a console is there. `/console/` was public before.
- Two versions of the CLI behave differently for a while. The docs carry that in one place.

## Follow-up

- [ ] The maintainer releases `0.3.0-beta.2` after the merge and copies the *Breaking changes* entry into its notes (`RELEASING.md`).

## Rationale

See [rationale.md](rationale.md).
