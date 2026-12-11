# 0051. File column link: rationale

## Context

Spec 0028 made `file` one of the nine column types and stored it as a bare `uuid` with no foreign key, "wired to Storage in M4". Spec 0041 built Storage with its own `storage` schema behind the platform wall, and spec 0043 gave each bucket its own rules, signed links and plain public links. Nothing joins the two yet: a `file` value is any UUID, a row read answers that UUID, and deleting a row leaves its files behind.

Three walls shape the design. Modules never read each other's tables and one transaction never spans two modules, so the Database module cannot join `storage.files` or hold a lock on it. Tenant SQL runs under the project's roles with row level security, and those roles hold no right in `storage`, so a foreign key or trigger into Storage is out. And Storage decides every file action with `StorageAccess` on the bucket's stored rules, so a link minted on the Database side would be a second access path.

The security bar is the one feature 43 set: a caller must never reach a file they cannot read, or a file of another bucket or project, by any route. A row is a new route: a table rule such as `read: ["users"]` can hand every user a row whose file is private to its owner. Deleting files with a row is a new route too, and it runs after the request, so the decision about whose rights apply must travel with it.

## Options considered

### Option 1: ID in the column, bucket on the column, Storage decides through a Contracts interface (chosen)

The column keeps the file's UUID; the schema document names one bucket per column. A Contracts interface answered by Storage checks values on write, mints a link per answered value for the reading caller, and queues the delete job inside the row delete's transaction.

**Pros**:
- Every file decision stays in `StorageAccess`; the Database module reads no Storage table.
- No tenant DDL and no data change; existing columns keep their values.
- Links work in `<img>` with no header and cache within a step.

**Cons**:
- A value can dangle, since nothing enforces the reference.
- One extra Storage read per bucket per answer.

### Option 2: a real reference into `storage.files`

A foreign key (or a trigger) from each file column to `storage.files(id)`, with `ON DELETE` choices like relations.

**Pros**:
- No dangling values; Postgres keeps the reference.

**Cons**:
- Tenant roles would need rights in the `storage` schema, and Storage's tables would be bound to every project's tables, breaking the module and tenancy walls.
- A cascade from Storage into tenant tables writes no row events or audit rows.

### Option 3: links for anyone who can read the row

The row's read rule alone decides; every answered file value carries a signed link.

**Pros**:
- Simplest: no per caller decision on the Storage side.

**Cons**:
- A table more open than its bucket publishes private files; it makes the bucket's read rule meaningless through rows.

### Option 4: links only on request, through a `select` expansion

The column stays a string; `select=*,photo(url)` adds a link object like a relation expansion.

**Pros**:
- The default answer keeps its shape; links cost nothing unless asked for.

**Cons**:
- The default read gives no usable link, which is the feature's point; every client has to learn the expansion.
- Two shapes for one column depending on `select`.

## Rationale

Option 1 is the only one that keeps both walls and the single access decision. Option 2 would give integrity but costs the module boundary and the tenant role model, which every later feature relies on; a dangling value is cheap to define instead (no link, same as hidden). Option 3 fails the security bar outright. Option 4 is sound but fails the scope's "reading the row returns a usable link", and it would still need the same per caller decision underneath, so Option 1 takes its decision path and answers the link by default.

The link is a signed `v1` link rather than a link to the REST download because an app puts it straight into markup, which sends no header. Stepping the expiry keeps the URL stable for a few minutes, so a list refreshed every few seconds does not download every image again. Because the link is the same HMAC `file.sign_url` makes, every voiding rule of spec 0043 applies with no new code.

For deletes, the decision must be both atomic with the row delete and made with the deleting caller's rights. Queuing a Storage job inside the row delete's transaction gives the first (the same pattern `IAuthEmails.QueueAsync` uses), and carrying the caller's facts in the job gives the second while still checking the rules and owners of when the job runs. Keeping files the caller may not delete, instead of refusing the row delete, avoids letting a hidden file block a delete or reveal itself.

### Evidence: what exists today

- `ColumnTypes.SqlType(File)` is `uuid`; `OperationValidator` refuses a default on file columns; `RowTable` reads file values as `ValueKind.Uuid`; `TypeModel` has `TypeKind.File`, written as `string` in TypeScript.
- `StorageAccess` holds `CanRead`, `CanDelete` and `ReadScopeOf`; `SignedLinks` builds the `v1` message over project, bucket name, file ID, blob ID and expiry; `file.serve` refuses an `expires` more than `SignedUrls:MaxLifetime` plus 1 minute ahead, which is why `Lifetime + Step` is capped.
- `IAuthEmails.QueueAsync(DbConnection, DbTransaction, ...)` is the precedent for a module enqueuing work in another module's open transaction.
- `PermissionCaller` lives in `Orvano.Infrastructure`, which `Orvano.Contracts` cannot reference, hence `RulesCaller`.

### Cross check

A read only review on another model (2026-12-10) found the gaps this spec now settles: idempotent replays carry the first answer's links (as `file.sign_url` already does), the bucket check sits outside the pure planner and before the apply's schema lock, the stored document writes the two fields only on file columns, the delete job's organization, lock order, retries and stale caller facts, the second connection of the write check, turning on `delete` as a destructive plan change, `RowFilter` matching old UUID text, public buckets and agents in the security model, and one field error for a column with no bucket.
