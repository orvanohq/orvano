# 0030. Permission engine and RLS: rationale

## Context

Orvano's tables (spec 0028) are real Postgres tables in each project's schema, with `owner_id` on every one, row level security enabled with no policies, and table wide grants to the project's `api` role. So far nothing reads them except the owner role during a migration: the `api` role sees no row and can insert none. The design spec promises one permission language across database, storage and functions, compiled to Postgres RLS where possible, with five principals, four actions, an owner rule, server keys that bypass rules and agent tokens that do not unless they hold `admin`.

Everything after this feature depends on it. The Rows API (feature 31) turns caller input into SQL and must run every statement as the right role with the right claims; storage (43), realtime and functions need the same rules evaluated where no SQL runs; the console permissions page (34) and the MCP tool `set_table_permissions` (39) need a model they can read and change. A mistake here leaks one user's data to another, which is why the feature is Beta.

Several forces pull on the design. Spec 0005 already sets `orvano.claims` for one transaction but left its shape and the home of `auth.uid()` open; tenant roles cannot see the `auth` schema, and any SQL in the session could rewrite the claims, so they are only trustworthy while Orvano writes every statement. Spec 0027 gives labels read fresh with the session on every request, through `IEndUserClaims`. Spec 0028 made every schema change a stored, reviewable plan and asked that rules become an operation of that planner; it also flagged that foreign key checks and cascades run as the table owner and ignore RLS. Spec 0016 says an anonymous endpoint never reads a token, which leaves no route that serves both guests and users. And the generator accepts no polymorphic bodies, so every shape must stay flat or a plain nested object.

Without a decision, feature 31 cannot start, and every later service would invent its own access check.

## Options considered

### Option 1: Rules in the schema document, four fixed policies per table, shared claim functions, one caller runner

Rules are four lists per table in `db_meta.schemas`, changed only by a `set_rules` migration operation. The planner compiles them into four permissive policies per table (`orvano_read`, `orvano_create`, `orvano_update`, `orvano_delete`) that call functions in a shared `orvano_rls` schema reading `orvano.claims`. One scoped `ICallerDatabase` decides each request's role and claims, and a C# evaluator mirrors the policies for services without SQL.

**Pros**:
- Postgres enforces isolation, so a later query builder bug cannot leak rows.
- Rule changes are plans with SQL, warnings, history and staleness, exactly as the console, CLI and agents already use.
- One place decides access and builds claims; one model is reused by every service.

**Cons**:
- A rule change is a migration, slower than a switch.
- Foreign keys still ignore RLS; the Rows API must add a check.
- The evaluator duplicates the SQL semantics, kept equal only by tests.

### Option 2: Rules checked in C# and added as `WHERE` clauses, no RLS

The Rows API reads the rules and appends a filter for read, update and delete, and checks create in C#; every statement runs as the owner role.

**Pros**:
- One implementation for every service, no SQL policies.
- Rule changes need no DDL and take effect at once.

**Cons**:
- Every query path must remember to add the filter; one forgotten path leaks every row (the failure mode Beta exists for).
- Contradicts the design spec ("compiled to Postgres RLS") and spec 0005's split of `api` and `owner` roles.
- The SQL console (35) and any future raw path would bypass rules entirely.

### Option 3: One policy per principal

Each principal in each list becomes its own permissive policy (`orvano_read_any`, `orvano_read_label_pro`, ...); Postgres ORs them.

**Pros**:
- A change adds or drops only the affected policies.
- `pg_policies` reads one line per rule.

**Cons**:
- Policy names must encode principals (user IDs, labels), with length and collision limits.
- "Update needs read" and "create pins the owner" must be repeated in every policy, or become restrictive policies that are easy to get wrong.
- Planning depends on what exists, not only on the final lists.

### Option 4: Generic policies that look rules up at run time

Every table gets the same four policies calling `orvano_rls.allowed(table, action, owner_id)`, which reads the rules from a table at query time.

**Pros**:
- A rule change is a row update, no DDL, effective at once.
- Policies never change after table creation.

**Cons**:
- The rules table must be readable by tenant roles (another grant surface), or the function must be `SECURITY DEFINER`, which is a classic escalation path.
- Every row check runs a lookup; Postgres cannot fold the rules into the plan.
- A rules change would bypass the migration plan, so feature 34 and agents lose preview and history.

## Rationale

Option 1 is the only one that keeps Postgres as the final wall (the force that made this feature Beta) while fitting the paths that already exist. Spec 0028 built a versioned schema document and a planner whose plans the console, the CLI, MCP and the approval queue all pass around; putting rules there means a rule change is reviewed, staled and recorded with no new machinery, and the Rows API reads columns and rules from one cached version. Option 2 trades the wall for convenience: one missed filter and a later feature leaks everything, and the SQL console would read around it. Option 4 keeps policies static but needs either new tenant grants or a definer function, and it moves rule changes out of the plan. Option 3 is workable but turns principals into object names and spreads the cross action rules over many policies.

Within Option 1, the smaller calls follow the same forces. Fixed policy names and a full drop and create per `set_rules` make the SQL a pure function of the lists, which is what spec 0028's "plan again and compare" needs. The claim functions live in a shared schema because the design spec's `auth.uid()` cannot be reached by tenant roles, and a copy per project schema could be replaced by the project's owner role and would need an upgrade per project; a shared, code owned schema refreshed at each start upgrades itself. `uid` travels as a UUID because `owner_id` is one. `guests` means "no app user" so a guest and an agent without `admin` (the engineer's pick) match it without listing caller types in every policy. Update and delete include read, and create pins `owner_id` to the caller or nobody, so the policies hold for any statement shape rather than only the ones the Rows API happens to send, and the evaluator can mirror them exactly.

The engineer's picks settle the rest: agents without `admin` behave like guests, opening a table is a warning (consistent with spec 0028's "only data loss needs confirm"), the owner rule stays on `owner_id`, and project members bypass behind their role marks so the table editor can show every row. Server keys stay on the owner role as spec 0005 already decided, rather than adding a third role now. The foreign key leak is real but narrow and standard in Postgres; documenting it and handing a readability check to the Rows API covers the part a caller can probe, while forbidding cascades would cost a useful feature.

