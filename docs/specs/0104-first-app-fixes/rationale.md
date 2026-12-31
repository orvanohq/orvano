# 0104. First app fixes: why

## Context

`RELEASING.md`, *The first public beta*, step 11 asks for a try as a stranger before the beta is announced. A clean server was installed with the landing page's command, and a coding agent followed the first app guide with only the public docs. It worked the first time. These are the findings, each confirmed in the code first:

| # | Finding | Confirmed |
|---|---|---|
| 1 | `db migrate up` applies without asking when there is no terminal | The question ran only when `context.Interactive`. `orvano apply` did the same for a plan with no delete (spec 0075, AC-14). Every other command that asks stops |
| 2 | The question shows files and counts | `Summarize` printed names, operation counts and the number of SQL statements |
| 3 | "A misspelled column does not compile" is not checked by the guide | Node strips types. With `tsc` and the published SDK a wrong column in `insert` and in `select` both fail |
| 4 | The guide never names the database | It did not |
| 5 | Signing in needs a person | `login` shows the code with no terminal too and waits for `expires_in`, 10 minutes; with `CI` set it stops |
| 6 | `/` answers JSON | `route.not_found`, with a hint about `/v1/` |
| 7 | 15 errors on the first start | Npgsql's migrator reads the history table before it creates it, once per schema |
| 8 | A table with no rules answers `404` to app users | On purpose (spec 0030), and nothing told the author of the migration |

Most new users are expected to work through a coding agent, and an agent's shell is no terminal, so finding 1 matters most.

## The interview, answered

| Question | Answer | Why |
|---|---|---|
| Stop with exit `2` or `8`? | `8` `cli.confirmation_required` | Every other missing confirmation uses it, and `apply` already did for deletes |
| Should `--confirm` count as the yes? | No | It names what is lost. The other files of the same run still need a yes, and one rule is easier to teach |
| Does an agent token need `--yes`? | Yes | The token says who calls, not that anybody read the plan |
| Print the plan with `--json`? | Inside the one error object | Spec 0031, AC-7 allows one object on stderr |
| Take the words from the server? | No, the CLI writes them | A new field would change the contract, and an older server would not send it |
| A page at `/`, or a redirect? | A redirect | The console says what to do in each state: set up, sign in, projects. A page would be one more thing to keep |
| Redirect always, or by `Accept`? | By `Accept` | A client that asks for JSON or anything keeps its answer |
| Permanent redirect? | No, `302` and `no-store` | A browser would remember a permanent one for good |

## Options considered

### Asking without a terminal

1. **Stop and name `--yes`** (chosen). Safe by default, the same as the other commands. It breaks scripts, which the beta allows and the docs list.
2. **Keep applying and fix the docs.** Breaks nobody, but an agent changes a database nobody agreed to change.
3. **Stop only for risky plans.** Fewer stops, but nobody can predict which plans, and opening a table to anyone is not a drop.

### The first start

1. **Create the history table first** (chosen). No failing query, so Postgres stays quiet too, and it uses EF Core's own statement.
2. **Lower the log level of failed commands during startup.** Hides a migration that really fails, and Postgres still logs its 15 lines.
3. **Replace the history repository.** Uses EF Core internals that change between versions.

### The plain address

1. **Redirect in orvano, by `Accept`** (chosen). Works behind any proxy.
2. **A redirect in the Caddyfile.** Missing on Coolify and Dokploy, and a server keeps its old Caddyfile until an upgrade.

## Rationale

The first hour decides whether somebody trusts the tool with data. A change nobody confirmed costs more trust than one more flag. Option 1 of each group removes the cause and leaves everything that was right alone: the check, the approvals, the `404` and the refusals.

## References

None.
