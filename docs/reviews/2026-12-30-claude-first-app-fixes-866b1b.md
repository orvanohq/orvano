# Review, claude/first-app-fixes-866b1b, 2026-12-30

**Reviewed by**: claude-sonnet-5-6 (author on claude-opus-5-6)
**Scope**: 49 files, branch vs origin/main (merge base 3d089358)
**Verdict**: Changes requested

## Summary
The branch makes `db migrate up` and `apply` stop without a yes, adds plain change lines, redirects browsers from `/` to the console, makes the history table first, and updates the docs. The stop rule holds on every path I traced, and no frozen migration or contract file changed. Three gaps remain. `apply --json` asks in a terminal without showing the plan. `apply` and `plan` print server refusals from migration files unescaped. The CLI reference page states the new safety rule as if the released CLI had it.

## Major
### 🟠 `apply --json` asks its questions without showing the plan, `cli/Orvano.Cli/Commands/Config/ApplyCommand.cs:143`
**Problem**: `PrintPlan` uses `Output.Notice`, and `Notice` writes nothing with `--json`. In a terminal, `orvano apply --json` then asks for names (from `Confirmations`) and "Apply these changes to ...?" with no plan above them. `db migrate up` handles this with its `asks` flag. `apply` has no such branch.
**Why it matters**: AC-2 says both commands always print the plan, and `--json` hides it only when no question follows. A person can answer yes, or type the names of things to delete, without having seen the change. The only test for this is for `up`.
**Suggested fix**: When a question will follow (interactive, and no `--yes` or a name missing, and `NeedsYes` or names), write the plan lines with `Output.Prompt`. Add an `apply --json` terminal test.

### 🟠 The reference page is false for the released CLI, `website/src/content/docs/docs/cli/reference.mdx:146`
**Problem**: The page now says "A command that would ask you to go on needs `--yes` instead, or it exits `8` and changes nothing." The exit code `8` row and the `cli.confirmation_required` row say the same for a migration and an apply. In `0.3.0-beta.1`, `db migrate up` and an `apply` with no delete run without `--yes` and change the project. The page has no "first beta" note on this rule and no link to Breaking changes. Its only "first beta" sentence is about JSON fields.
**Why it matters**: The website publishes at merge. A beta.1 user would believe a script or an agent cannot change anything without `--yes`. That is the unsafe direction to be wrong in. Spec 0104 ("What reaches people when") asks for exactly this note.
**Suggested fix**: Add one sentence at line 146 that says the first beta applied these without `--yes`, and link to `/docs/operate/compatibility/#breaking-changes`. `config-as-code.mdx` and `quickstart.mdx` already do this well.

### 🟠 Text from a migration file can still reach the terminal through `apply` and `plan`, `cli/Orvano.Cli/Commands/Config/ConfigPlanner.cs:162`
**Problem**: `TextLines` prints a refusal's `detail`, `hint` and field errors as they are (lines 154 to 162 and 192 to 195). The server's principal check echoes the bad value from the file, for example `'<value>' is not a principal`, cut to 80 characters and not escaped. A rule such as `"read": ["\u001b[2J..."]` therefore writes an escape sequence on `orvano plan`, and on `apply` through `PrintPlan` before the refusal is thrown. `db migrate up` is safe, since its errors go through `Output.Error`. The same class exists at `ApplyCommand.cs:95`, where the dry run prints `ConfirmNames` raw. Those names come straight from the files when no check ran (a new database, or more than 500 operations).
**Why it matters**: AC-5 says errors are escaped the same way. A migration from a cloned repository can clear or rewrite what the person reads before they say yes. I found this by reading the code and did not run it.
**Suggested fix**: Pass the refusal texts through `MigrationChanges.Clean` and the confirm names through `Printable`. Add a `plan` test with an escape character in a rule.

## Minor
### 🟡 The hint does not always run the same command, `cli/Orvano.Cli/Commands/Db/Rerun.cs:46`
**Problem**: Invisible characters are turned into `\uXXXX` before quoting. A `--reason` may hold a line feed, so the pasted command sends the text `\u000A` instead. Quoting is for POSIX shells only. In `cmd.exe` single quotes are literal, so a reason with spaces or a `--plan C:\...` path breaks on Windows, which the CLI ships for.
**Why it matters**: AC-1 asks for the exact command.
**Suggested fix**: Quote for the platform, or say in the hint that the value must be given again when it cannot be shown faithfully.

### 🟡 A mid run refusal of `apply --plan` hints a command that cannot work, `cli/Orvano.Cli/Commands/Db/MigrationRunner.cs:95`
**Problem**: When a later file asks for a new name, earlier changes are already made. The hint repeats `--plan <file>`, and the digest no longer matches, so the pasted command ends in `cli.plan_stale`. This same refusal also carries no `error.plan`, which AC-6 asks of the errors of AC-1 to AC-3.
**Suggested fix**: Leave `--plan` out of the hint once something ran, or tell the person to make a new plan.

## Nits
- ⚪ `cli/Orvano.Cli/Commands/Db/MigrationChanges.cs:233`: with no server check (a new database in `apply`, or over 500 operations) a JSON default written over several lines shows `\u000A` in its change line. Writing the value compact would read better.
- ⚪ `server/src/Orvano.Host/ConsoleFiles/ConsoleFilesEndpoints.cs:87`: only the `302` carries `Vary: Accept`. A shared cache that keeps the `404` for `/` could give it to a browser.
- ⚪ `cli/AGENTS.md` and `website/AGENTS.md` have uncommitted edits in the worktree. They read well. They are not part of the reviewed range.

## Strengths
- One `Rerun` builder and one `MigrationChanges` class replace two drifting confirmation paths, and `apply` and `up` now share the name asking.
- The closed table result follows renames and drops across files and matches the server's `IsClosedTo` for a table with no rules.
- `MigrationRunner` creates the history table through EF Core itself, under the existing bootstrap lock, and lowers no log level. An empty history table is read as no history, so a stopped start repeats cleanly.
- The `/` redirect sits after the host branches, is not an endpoint, and is tested for site and custom domain hosts.

## Test coverage
`Orvano.Cli.Tests` without the integration classes passes, 1228 of 1228. The full project run had 2 failures in `CliIntegrationTests` against the shared test server, answering `agent_token.revoked`. The server's single use tokens look already spent by an earlier run, so I do not count them against this branch, but rerun them on a fresh server. I did not run the server, website or smoke tests. New logic is well covered. Missing: `apply --json` in a terminal, and escaping of refusals in `plan` and `apply`.

## What was done about it

- **Major, all three**: fixed. `apply` shows its plan before any question, with `--json` too. Every line of a plan, and the names a dry run lists, are escaped in one place. The reference page says what the first beta did and links to *Breaking changes*. Tests: `Apply_in_a_terminal_shows_the_plan_before_its_questions_with_json_too`, `A_refusal_that_repeats_a_file_cannot_write_to_the_terminal_from_plan_or_apply`.
- **Minor, the hint on Windows**: fixed. Double quotes there, and a character a Windows shell acts on inside them is spelled out. A line break in a reason is spelled out too, and the spec now says so.
- **Minor, `apply --plan` stopped in the middle**: fixed. The hint is `orvano plan` first, then the command without `--plan`. The spec and the reference page now say that a refusal in the middle carries no `error.plan`, since that plan no longer holds.
- **Nit, a default over several lines**: fixed, it shows on one line.
- **Nit, `Vary` on the `404`**: no change. That answer already says `Cache-Control: no-store`, so no cache keeps it.
- **Nit, the two context files**: committed with this review.
