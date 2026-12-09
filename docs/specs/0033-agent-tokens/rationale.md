# 0033. Agent tokens: rationale

## Context

Orvano promises that a coding agent can build a whole app against a self hosted server, safely. Today an agent has only two ways in, and both are wrong for it. A server key (`ork_`, spec 0013) skips every permission rule, never has to expire, and is meant to live in a backend for months. A CLI login (`orl_`, spec 0031) carries a person's full console role across every project, including members, invitations, keys and instance settings. Handing either to an agent means a single bad prompt, a leaked config file or a confused tool call can do anything that credential can.

The design spec fixes the shape of the answer: an agent token (`ora_…`) bound to one project, scoped, expiring after 8 hours by default, optionally dry run only, recording the person who issued it, never bypassing permission rules without an `admin` scope, tagged in the audit log, and revocable. The surrounding pieces are already built: the permission engine reads `admin` from `CallerScopes` and gives agents guest claims (spec 0030), the audit log stores `agent` actors with `agt_` IDs (spec 0014), the rate limiter has an agent tier (spec 0006), and the user token stage already ignores `ora_` (spec 0016). What is missing is the token itself, how it is issued and ended, and exactly what it may call.

The hard part is reach. The MCP server (feature 39) needs agents to read the schema and plan and apply migrations, which are `management` endpoints guarded by role marks meant for people. The approval queue (feature 75) will later hold destructive changes, but it does not exist yet. And because a person issues the token, the token's power must track that person: if they are demoted, removed, or their own credentials are compromised, their agents must lose power too.

This runs at the Beta tier: it is a credential, and the scope places agent tokens among the security critical features.

## Options considered

### Option 1: an opaque token in a new Ai module, scopes plus the issuer's live role, an explicit agent mark on management endpoints

A random `ora_` secret stored as a hash in `ai.agent_tokens`, looked up on every request with the issuer's membership. It may call `client` and `server` endpoints by scope, and only those `management` endpoints that carry `.AllowsAgents(scope)`, where the role mark is checked against the issuer's current role.

**Pros**:
- Revocation, removal and demotion apply on the next request, with no cache to expire.
- An agent's reach grows one endpoint at a time, by an explicit, tested mark.
- Lives where the design puts it, beside MCP and approvals.

**Cons**:
- Two database reads per agent request.
- A new module, schema, consumers and jobs.

### Option 2: signed JWT agent tokens

A token signed with the project's key, carrying scopes, project, expiry and issuer as claims, checked without a database read.

**Pros**:
- No lookup per request; scales without the database.

**Cons**:
- Revocation needs a denylist read on every request anyway, which loses the only advantage.
- The issuer's live role still needs a membership read, and a long JWT is harder to scan for than a fixed prefix.

### Option 3: agent tokens as API keys with a flag

Reuse `projects.api_keys` with `kind = 'agent'`, an issuer column and the roll machinery.

**Pros**:
- The least new code; the console section and lookup already exist.

**Cons**:
- Keys bypass rules and reach only `client` and `server`; agents need the opposite on both counts, so every key rule grows an exception.
- Short lived, many, issuer bound tokens fight the key's lifecycle (roll, no trim, no issuer).

### Option 4: an agent acts as its issuer's CLI login, filtered by scope

The token is a child of a person's CLI login and inherits its role on every `management` endpoint, minus scopes.

**Pros**:
- No endpoint needs a new mark; everything a person can do, an agent can do with the right scope.

**Cons**:
- An agent could manage members, keys, invitations and settings, and reach every project of the organization.
- The project binding, the core promise, would need a second mechanism.

## Rationale

Option 1 fits the forces in the Context. The safety story rests on three facts that must hold at once: the token is bound to one project, it never exceeds its scopes, and it never exceeds its issuer. Only a per request lookup makes all three immediate, and the project already pays that cost for keys and CLI logins without trouble, so Option 2's saving is illusory once revocation and the issuer's role are counted. Option 3 inverts two of the token's defining rules (bypass and reach), and Option 4 gives an agent exactly the person sized power the feature exists to avoid.

The explicit `.AllowsAgents` mark is the load bearing choice. Role marks describe what a person may do; they say nothing about what a machine should do unsupervised. Opening `management` endpoints one by one, with a coverage test, means a new endpoint is closed to agents until someone decides otherwise, which is the safe default for a feature whose whole point is containment. The first set (schema, tables, migrations, the project overview) is exactly what the MCP server needs to create a table and query it.

Checking the issuer's live role on every call, and requiring a developer issuer for every write even on `client` endpoints, closes the gap where a demoted person's agent could still write rows through the Rows API, whose endpoints carry no role mark. Refusing destructive applies now, rather than leaving it to the MCP layer, keeps the rule where the HTTP call lands: an agent with a token can always skip a tool and call the API directly. Ending tokens on the issuer's own security events follows the CLI login precedent: a person who signs out everywhere is saying "my credentials may be compromised", and their delegations are credentials too.

The smaller calls (a duration for lifetime, the token's name as the agent's name, the trim, the audit read path limited to the agent's own actions) each keep the surface minimal while answering a question a later feature would otherwise have to reopen.

### Engineer's choices

The engineer picked every recommended option: management reach limited to schema, migrations and the project overview; scopes plus the issuer's live role; refusing dry run only changes with a hint; a new `Ai` module; lifetimes of 5 minutes to 30 days; CLI token management plus accepting `ora_`; ending tokens on sign out everywhere, password changes and resets, deletion and removal; and an agent reading only its own audit events.

### Why the calls made while writing

- **Opaque over JWT**: see Option 2.
- **No cache**: a revoked token working for even a minute contradicts "can be revoked"; two indexed reads are cheap next to the work an agent request does.
- **`expires_in_seconds`**: agents and CI hosts often have skewed clocks; a duration avoids a refused or surprisingly short token.
- **Name as the agent's name**: the audit log shows one name per actor; a second field would need a rule for which one shows.
- **Issuer on the row, not on audit rows**: the `agent_token.created` audit row is immutable and permanent, so "issued by whom" survives the trim without changing `core.audit_events`.
- **Ending through a consumer and job**: Auth must not reach into `ai` tables, and events give the revocations real audit rows. Removal and deletion are immediate anyway through the membership read.
- **Trim after 30 days**: an 8 hour token per agent session makes thousands of rows a year per busy project.
- **Shared refusal codes in `CredentialErrors`**: the contract post pass already declares credential codes on every operation; agents reuse that path.
