# 0097. Security review and threat model: rationale

## Context

Orvano is about to leave the private alpha. From the public beta (feature 100) on, people who are not its authors will run it on their own servers, put real users' data in it, and point agents and tenant code at it. Each of the 96 specs so far wrote its own security rules, and the root `AGENTS.md` collects them as invariants, but nothing yet says which boundary each rule guards, which attacker it stops, or whether the code really enforces it everywhere. A rule that is written down and enforced on nine endpoints of ten is the most dangerous kind.

The forces: the product is multi tenant by design (one Postgres, one process, many projects), it runs code it did not write (functions and Next.js sites), it hands out many credential kinds (seven at last count), it talks to addresses tenants choose (webhooks, OAuth client metadata, custom domains), and it lets AI agents act with real privileges. Each of those is a boundary where a small bug becomes a cross tenant leak or a host escape. The repo is public, so any unfixed finding written down in it is a public disclosure.

Not deciding leaves the first public users to find the gaps, and leaves contributors without a yardstick for a change that widens a boundary.

## Options considered

### Option 1: STRIDE per trust boundary

List every trust boundary, and for each, walk the six STRIDE kinds (spoofing, tampering, repudiation, information disclosure, denial of service, elevation of privilege). Each threat row names its control and the test that proves it.

**Pros**:
- Maps one to one onto the code's structure: each boundary has an owner module and a set of root `AGENTS.md` rules, so the review splits cleanly into milestones and parallel reviewers.
- Systematic coverage: the six kinds are a checklist that catches the threat nobody thought of (repudiation and denial of service are easy to forget).
- Easy to keep current: a new boundary is a new section; a widened one is a new row.

**Cons**:
- Can be shallow on a multi step attack that crosses several boundaries (a chain).
- Produces many rows that say "enforced, see test X", which is noise if not kept tight.

### Option 2: Attack trees per asset

For each asset (another project's data, the host, the master key), draw the tree of ways to reach it, with the controls on each branch.

**Pros**:
- Good at chains: it shows that a weak link two steps away matters.
- Prioritises by asset value.

**Cons**:
- Trees for eight assets across twenty boundaries get large and repetitive (most branches pass through the same boundaries).
- Harder to keep current: a change to one boundary touches many trees.
- Harder to split into review milestones.

### Option 3: Checklist review against OWASP ASVS only

Use the OWASP Application Security Verification Standard as the checklist and skip a product specific model.

**Pros**:
- Industry standard, quick to start.

**Cons**:
- Generic: says nothing about Orvano's own boundaries (the sandbox, agents, approvals, RLS per project, custom domains), which is where the real risk is.
- Produces a pass or fail list, not a model contributors can extend.

## Rationale

Option 1 fits a modular monolith whose security rules are already written per boundary: the root `AGENTS.md` rules become the controls column, and the review becomes "is each control really there, on every path". The weakness of STRIDE per boundary (chains) is covered by the asset register and the severity scale: a finding is rated by the asset it finally reaches, so a link in a chain to A3 or A5 is rated as such. ASVS (Option 3) stays useful as a reviewer's prompt for classic web bugs inside a boundary (session handling, input validation), but not as the model. Attack trees (Option 2) are the right tool for a deep dive on one asset, and an external pen test (Deferred on the scope) is the right place for that.

The severity scale ties "high" to the scope's done line in one sentence: anything that crosses a project, an account, the sandbox or a secret, reachable by an attacker the model admits, is high and must be fixed here. An `admin` member is trusted inside the instance's projects, because the console already lets an `admin` do almost anything there; counting that as a finding would drown the real ones.

The cross check (Sonnet, 2026-12-16) added boundaries B18 to B20 (email and signed anonymous links, logs and telemetry, secrets and the database connection), the row and finding ID formats, the review process, the drift test, the rule that unfixed findings of any severity carry no exploit detail, and the severity wording for roles and denial of service.

The threat model lives in `docs/security/`, not in this spec, because it outlives the review: later specs update it (AC-9). The findings stay in the spec, because they are this review's record. The public page is short and plain, because a self hoster needs "what is my job", not STRIDE tables.

## Review coverage

Filled in by `/develop`: per boundary, a table `Invariant | Enforced by | Result` with each root `AGENTS.md` rule that touches it, the code that enforces it, and `enforced` or the finding ID. Reported findings that did not hold are listed at the end of each block with one line on why.

## References

**Project sources**:
- Root `AGENTS.md` (the Rules section) and the area `AGENTS.md` files.
- Specs 0010 to 0096, each for its own boundary.
- `SECURITY.md`.

**Practices & standards**:
- STRIDE threat modelling per trust boundary (Microsoft's threat modelling method).
- OWASP Application Security Verification Standard, as the reviewer's prompt for classic web bugs.
- Coordinated disclosure: no public exploit detail before a fix.
