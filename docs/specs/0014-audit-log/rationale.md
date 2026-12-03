# 0014. Audit log: rationale

The decision record for [spec 0014](index.md). `/develop` does not need this file.

## Context

Spec 0005 built `core.audit_events` and the writer, and every feature since (27 event types across Auth, Projects and Secrets) writes a row with each change. Nothing reads those rows yet: the console page is a stub, there is no endpoint, and the app login may not even select from the table. Spec 0005 also left one promise open: proof that not even the owner login can edit a row. Today the owner can run any `UPDATE` or `DELETE` it likes.

The forces:

- **Trust.** An audit log is only worth reading if the reader can believe it. The realistic threats on a self hosted server are a bug in Orvano's own code, a script run by hand, and a stolen application credential. A person with superuser rights on the database can always rewrite anything stored in it.
- **Volume.** Spec 0005 says every state change writes an audit row. Today that is a few rows per admin action. Once the Rows API exists it could be a row per data change, on a table that never shrinks.
- **Personal data.** Rows hold emails, names and IP addresses. Keeping them for ever is hard to defend for a self hoster with a privacy duty, and "cannot be deleted" pulls the other way.
- **Completeness.** The scope's done line says every change records its actor, action, target, diff, IP and time. That holds only as long as every later feature remembers to write the row, and nothing enforces it.
- **Boundaries.** The table lives in the `core` schema, which Infrastructure owns. Modules may not read each other's tables. The design spec's folder note puts "audit" under the Projects module.
- **Who reads.** Spec 0011 made reading the instance audit log admin only. The sixteen key scopes of spec 0013 hold no audit scope, and agent tokens do not exist yet.
- **Cost of running it.** Orvano is one process and one Postgres. Anything that needs another service, or a lock every write must take, is out of proportion for v1.

Without a decision, the rows keep piling up unread, the immutability promise stays open, and the first feature to forget its audit row goes unnoticed.

## Options considered

### Option 1: Guard triggers, plain SQL reads from Infrastructure, an optional guarded trim

Triggers on the table refuse `UPDATE`, `TRUNCATE` and `DELETE` for every role. The app login gains `SELECT`, and a small `Audit/` folder in Infrastructure serves a filtered, paged list to admins. A retention setting, off by default, trims through one `SECURITY DEFINER` function that never touches rows younger than 90 days and records each trim.

**Pros**:
- No new part to run, and no cost on the write path beyond the indexes.
- Stops the threats that are real here: bugs, hand run scripts, a stolen app login.
- Reads are ordinary indexed SQL that the planner handles well.
- Gives the self hoster a control over disk use and over how long personal data is kept.

**Cons**:
- A person with the owner password can drop the triggers; tampering is refused, not detectable afterwards.
- Seven indexes on a table every change writes to.
- A delete path exists at all, which is one more thing to get exactly right.

### Option 2: The same, plus a chain of hashed checkpoints

As Option 1, and a background job hashes rows in order into checkpoints, each holding the hash of the one before. A verify command recomputes the chain.

**Pros**:
- Tampering becomes detectable even by someone who dropped the triggers, as long as a checkpoint was copied elsewhere.
- No lock on the write path, since the job hashes after the fact.

**Cons**:
- The chain only proves anything if checkpoints leave the server; inside the same database the same person can rewrite them too.
- A trim breaks the chain's start and needs its own handling.
- A job, a table, a command and their tests for a guarantee nobody has asked for yet.

### Option 3: A hash in every row

Each row stores the hash of the previous row, written inside the change's own transaction.

**Pros**:
- The strongest proof: any edit or gap is visible from the rows alone.

**Cons**:
- Every change in the product must take one shared lock to know "the previous row", so all writes queue behind each other.
- Concurrent transactions make "previous" ambiguous without that lock.
- The same weakness as Option 2 when nothing leaves the server.

### Option 4: No delete path, monthly partitions for later

Keep every row for ever in v1 and split the table by month now, so old months can be dropped cheaply one day.

**Pros**:
- The purest reading of "immutable".
- Trimming at high volume would be a cheap partition drop.

**Cons**:
- Disk only grows, and personal data is kept with no way out.
- Partition upkeep (making next month's partition, a primary key that includes the time) is paid now, before any feature writes at that volume.
- Dropping a partition is as much a delete as a trim, so the rule question is only postponed.

## Rationale

The threats that are real on a self hosted server are stopped by triggers (Option 1), and the threat triggers do not stop, a person with the owner password, is not stopped by Options 2 or 3 either unless hashes are shipped off the server, which v1 has no place for. So the extra machinery would buy a promise the product cannot keep yet. Option 3 also puts a shared lock on every write, which no audit feature should cost.

Volume and personal data both argue for a way out, which rules out Option 4's "for ever", and partitions are a cost paid today for a volume that depends on a decision the Rows API has not made. A batched trim through one function is enough until then. The 90 day floor in the database is what keeps a delete path compatible with the trust force: the most a wrong setting, a bug or a stolen app login can do is remove history older than 90 days, and each removal leaves its own record in the same transaction.

Reading from Infrastructure follows the boundary force: the table is Infrastructure's, so Infrastructure serves it, and an allow list test keeps it that way now that the app login can select from it. Admin only by session follows spec 0011 and avoids inventing a scope or a project rule for callers (agents) whose design does not exist yet.

The coverage check answers the completeness force at the lowest cost. A combined writer would be safer by construction, but it would rewrite 27 call sites and still need escape hatches for the rows that are audit only (failed sign in, data keys). A check in the test hosts turns a forgotten audit row into a red build, the same way `RoleCoverageTests` and `ScopeCoverageTests` already work.

The engineer chose the recommended option on every question; no preference had to be argued against.
