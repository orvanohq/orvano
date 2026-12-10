# 0039. Read only SQL console: rationale

## Context

The design spec promises a read only SQL console in the Database area: `SELECT` only, in a read only transaction with a statement timeout. It is the first place Orvano runs SQL text it did not write. Spec 0005 named that the riskiest wall in the system: the app login can become every project's role (`SET ROLE` is checked against the login, not the current role), so one statement of caller text on it reaches every project. Spec 0005 recorded the raw SQL rule ("SQL text that Orvano did not generate never runs on a connection whose login can become another project's role") and handed its mechanism forward; spec 0028 moved it to this feature because typed migrations never needed it, and spec 0030 added that caller SQL must not run as a role that trusts `orvano.claims`, which any statement in a session can rewrite.

The guarantee has to hold in Postgres, not in the page or in a .NET check. A SQL text check can never be complete (comments, dollar quoting, data modifying `WITH`, functions with side effects, a `COMMIT` followed by a second statement), and a check that is the only wall fails open the first time it is wrong. Postgres offers several independent walls: role privileges, role level defaults, a read only transaction and the cursor grammar. (The extended protocol's one statement rule is not one of them: Npgsql splits a text on `;` itself and sends each part, so Orvano refuses any `;` before sending.) The design question is which of them to stack, which role the text runs as, and what that role may see.

Around the wall sit smaller forces. Members already read every row through the table editor under bypass (spec 0030), so the console should see the same rows or it is useless. A console query can be expensive, so it needs a timeout that the query itself cannot lift, caps on rows and bytes, and a limit on how many run at once. Results can be large and sensitive, so they must not land in the idempotency store, and the text of what was run is the only record of what was read. The role model (spec 0011) lets viewers make no `POST`.

## Options considered

### Option 1: A third login per project that can only read, plus the read only transaction and the cursor wrapper

Each project gets `prj_<s>_sql`, a login that is a member of nothing, holds only `SELECT` on its project's tables (with a `USING (true)` select policy so row level security lets it see every row) and defaults every transaction to read only. The console opens a fresh connection as that login, begins a read only transaction, wraps the text in `DECLARE ... CURSOR FOR`, fetches a capped number of rows and rolls back.

**Pros**:
- Four independent walls in Postgres; the privilege wall alone stops every write, DDL and role switch.
- The login can become no other role, which is exactly the raw SQL rule.
- No role that trusts claims is involved.
- The login is reusable by a later CLI command or MCP tool.

**Cons**:
- A third role per project, more repair work at startup, and a few more statements in every apply (the applier ensures the SQL role's grants and policy).
- A fresh connection per run costs a SCRAM handshake.
- The catalog stays readable, so object names of other projects are visible.

### Option 2: The app login with `SET ROLE` to the project's owner role inside a read only transaction

Reuse `ITenantDatabase` with bypass, set the transaction read only and run the text.

**Pros**:
- No new role, no new login, no repair work.
- Pooled connections, fast.

**Cons**:
- Breaks the raw SQL rule outright: the text runs on the app login, which can `SET ROLE` to any project's role (one `SELECT set_config('role', 'prj_other_owner', true), ...` reads another project).
- The owner role owns the tables, so the only write wall is the read only transaction; one escape writes as the owner.

### Option 3: A parser in .NET that allows only reads, on an existing role

Parse the text (for example with a Postgres grammar port), allow only plain `SELECT` trees without functions known to write, and run under the `api` or owner role.

**Pros**:
- Fine grained messages (which clause is not allowed).
- No database changes.

**Cons**:
- The parser is the wall, and it can never be complete across Postgres versions, extensions and functions.
- Still runs on a login that can become other roles.

### Option 4: A read only role per project used through `SET ROLE` from a dedicated shared console login

One shared login, member of every project's read only role, which sets the role per query.

**Pros**:
- One login, pooled connections.

**Cons**:
- The shared login can become every project's read only role, so caller text can read any project: the same flaw as Option 2, only read only.

## Rationale

Option 1 is the only option where the raw SQL rule holds by construction: the login that runs caller text can become no role at all, so no statement it runs reaches another project, and it holds no right to write, so no statement it runs changes anything, even if the read only transaction, the cursor and the keyword check were all removed (AC-3 tests exactly that). Options 2 and 4 put caller text on a login that can switch roles, which spec 0005 forbids; Option 3 trusts a parser with the whole guarantee. The costs of Option 1 (a third role, repair work, a handshake per run, a few statements per apply) are small and paid once per project or per run, while the failure modes it removes are the worst ones Orvano has.

Bypass through a `USING (true)` policy matches what members already see in the table editor, and keeps the console off any role whose policies read `orvano.claims`, as spec 0030 asked. The cursor wrapper is cheap and strong: Postgres's own grammar refuses every non query statement inside `DECLARE CURSOR`, `FETCH n` gives the row cap without a wrapper query, and refusing every `;` means Npgsql never has a second statement to split off and send. Closing the connection after each run removes the need to trust any session reset. The keyword check exists only for a clearer message.

Auditing every run with its text departs from spec 0014's "reads write nothing", on purpose: the table editor's reads follow the API's shape, while a console query can read anything in any shape, and its text is the only record of what was read. Writing it without an event follows the sign in failure precedent (an audit row, no state change). Failing closed when the row cannot be written keeps the record complete.

## Evidence: what the earlier specs settle

- Spec 0005: the raw SQL rule and its Follow-up ("Feature 35 must design the raw SQL wall before any migration file or console query runs. Do not accept that spec without it."); the app login can become every project's role; `REVOKE ALL ON DATABASE ... FROM PUBLIC` (so no `TEMP` for a new role); `REVOKE ALL ON SCHEMA public FROM PUBLIC`; the password derivation and SCRAM verifier pattern; project role names come only from a checked ID.
- Spec 0028: typed operations only, the raw SQL wall moved to feature 35; `create_table` grants per table with row level security enabled, not forced.
- Spec 0030: members on management endpoints bypass; the four `orvano_*` policies are `TO prj_<s>_api` and `set_rules` drops only those four names; caller SQL must not run as a role that trusts `orvano.claims`.
- Spec 0011: a viewer may make no change; `AccessCoverage` refuses a viewer mark on a `POST`.
- Spec 0014 and the sign in failure row of spec 0010: audit rows with no event exist for actions that change no state.
- Spec 0016 and 0031: endpoints that accept and ignore `Idempotency-Key`.
- `docs/design/spec.md`: the console promise (SELECT only, read only transaction, statement timeout); the MCP tool list has no SQL tool, the CLI list has no SQL command.

## Cross check

The drafted spec was read by a second model (read only) for decision completeness and Postgres correctness. Its findings, all applied to `index.md`:

- Npgsql splits a command text on `;` and sends the parts as separate statements, so the extended protocol does not stop a second statement. Applied: any `;` left after trimming the end refuses with `db.sql_not_a_query` (AC-9), and a test proves the walls hold with that check off (AC-10).
- Several SQLSTATEs were guessed. Applied: only `25006` maps to `db.sql_read_only`; everything else is `db.sql_failed` with its real SQLSTATE, and the test pins what Postgres 17 gives (AC-10).
- The privilege wall does not cover large objects, `pg_notify`, `set_config` or advisory locks. Applied: AC-3 says so, AC-10 and AC-11 show the read only transaction and closing the connection handle each.
- Postgres 16 and later give a role's non superuser creator an `ADMIN OPTION` membership. Applied: AC-1 allows exactly that one row and the repair keeps it.
- Setting the password in the create transaction would put the verifier through a logged connection. Applied: the role is created without a password, which is set lazily on `28P01` through the owner pool that has no logger (AC-14).
- Repair only added what was missing. Applied: repair restores the exact shape, revoking extras and recreating a changed policy (AC-5), set based, with a lock timeout savepoint.
- Memory and parallel workers were unbounded and values were read whole. Applied: role settings `work_mem`, `hash_mem_multiplier`, `max_parallel_workers_per_gather`, and streamed value reads with code point cutting (AC-1, AC-8).
- Type modifiers are not exposed without catalog queries Npgsql runs itself. Applied: types come from `format_type(oid, NULL)` over a `SchemaOnly` describe, before the caller's query runs (step 6).
- Output settings differ between servers. Applied: `DateStyle`, `IntervalStyle`, `TimeZone`, `extra_float_digits` and `bytea_output` pinned on the role.
- Grants added by the planner would change every stored plan. Applied: `MigrationApplier` calls `EnsureTablesAsync` in the apply transaction instead.
- `/v1/db/sql` could collide with the Rows route `/v1/db/{table}`. Applied: `sql` joins the reserved table names.
- `REPEATABLE READ` bought nothing for one `FETCH`; `transaction_timeout` needs Postgres 17. Applied: `READ COMMITTED`, no `transaction_timeout`.
- Audit outcomes, dry run duration, the per project gate, the error map, the abort path, the console's states and the `pg_hba.conf` note were underspecified. Applied: AC-11, AC-13, AC-15, AC-18, AC-20 to AC-24 and the error map table.

## Build notes

What the build found against the first text, and what the spec now says:

- Two first runs at once both met `28P01` and both sent `ALTER ROLE ... PASSWORD`; Postgres refused one with `tuple concurrently updated`, so that request answered `503`. AC-14 now takes a transaction advisory lock per login around the password set and the startup repair of the role.
- Revoking `PUBLIC`'s default `EXECUTE` on the project's functions is not the SQL login's to do: every role has it, the functions run with the caller's rights unless they are `SECURITY DEFINER`, and only the owner role creates them. AC-1 now asks for no grant of the login's own.
- Npgsql skips the rest of a `FETCH`'s rows when the reader closes; it does not keep them. AC-8 says so instead of "without reading the rest". The `FETCH` asks for at most `max_rows + 1` rows, so the skip is bounded.
- The request body limit is the API's `Api:MaxJsonBodyBytes`, which already answers anything over 1 MiB before the endpoint runs (AC-6).
- A test owner login that is not a superuser cannot revoke a membership a superuser granted. The repair stops with a clear error in that case (AC-5): an open wall is worse than a stopped start, and the bundled Postgres runs Orvano as a superuser, where it never happens.
- Postgres counts error positions in characters (code points), so the position in `detail` does too (AC-12).
