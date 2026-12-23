# 0101. Security follow-ups: rationale

## Context

Spec 0097 reviewed Orvano against its threat model and fixed what crossed a project, an account or the sandbox. What was left weakens a second wall or the fairness between tenants. The public beta (feature 100) puts Orvano on servers with tenants their operators do not know, so these matter now. The fixes touch many small places, must not change what apps see, and must work on one small server with Docker Compose, on Postgres logins with and without superuser, and on hosts with and without IPv6.

## Options considered

### Option 1: Fix each finding where its invariant is decided

Change the limiter, gate, grant or network that decides the invariant, and add a process only for the independent check on container bodies.

**Pros**:
- Small changes, each with its own failing test
- No new dependency

**Cons**:
- Many places in one feature
- One new container

### Option 2: Fix the medium findings only

**Pros**:
- Half the work

**Cons**:
- The low ones are mostly cheap, and several are the same code

### Option 3: Replace the parts (a rate limit service, a second database for the console, rootless Docker)

**Pros**:
- Stronger walls in places

**Cons**:
- Far more to run on one server, and a new stack for self hosters right before a beta

## Rationale

Option 1 keeps the shape the threat model describes. The decisions that were not obvious:

- **SQL console.** Moving coordination from advisory locks to row locks would touch 25 places and leave the same functions open to the next one. Secret lock names do not help, since the login can list held locks. Taking the functions away closes the class, and the catalog test keeps it closed. Refusing the console where that fails is better than a console that quietly is not contained.
- **IPv6.** A proxy protocol or host networking for Caddy would also show the real address, but both change how people deploy. Docker's own IPv6 network needs one line.
- **Build disk.** Docker can enforce a size only on some storage drivers. A memory disk costs memory, and refusing builds where Docker cannot enforce it stops functions on most default installs. That choice is the operator's, so the setting exists and the default takes the quota where it is free.
- **Transforms.** A fixed share per project wastes slots when one project is alone. Turns give the same protection and waste nothing.
- **Container bodies.** The socket proxy has no body filter beyond bind mounts (checked at 1.14.0). A check inside the executor is not independent of the executor. A small process between them is, at the cost of one container.
- **Shared addresses.** Raising the limit only moves the problem. Letting a known credential past a full limiter keeps the limit's purpose, since guessing uses unknown ones.
