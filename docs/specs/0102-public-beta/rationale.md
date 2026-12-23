# 0102. Public beta: why

## Context

Orvano has two alpha releases and a long list of finished features that only its maintainer has run. The next step is people who install it on their own servers and tell us what breaks. Three things are missing for that: a place to tell us, a promise about what an update may do to their app and data, and proof that the published files work together, not just the code in the repo.

Reading everything recorded as open turned up problems a stranger would meet on the first day. The check that runs after a release would have failed on the next tag, because the stack now requires a token it never wrote. An upgrade would have dropped the owner's own Compose changes. The local gate had not been able to start since the stack got its own Caddy image. None showed, because no tag was made since.

The maintainer releases, not this feature: tags, the release approval, DNS, environments and secrets stay with them. So the work must end in files that are true before the release and easy to turn after it.

## The interview, answered

The questions `/architect` asks, with the answer taken and why. None was left for the maintainer.

| Question | Answer | Why |
|---|---|---|
| Issues, Discussions, a chat or email? | Issues, with forms | It is on already, public and searchable, and needs no setting. Two places means people ask which one. |
| Do the forms need new labels? | No, `bug`, `enhancement` and `question` exist | A form with an unknown label silently adds none, and creating labels is the maintainer's. |
| Send diagnostics from the console into the issue? | No | The link would carry facts about someone's server to a third party. The form asks, the person decides. |
| A compatibility matrix per version? | One rule: the same version everywhere | All packages are released together with one number and only that set is tested. A matrix would promise pairs nobody ran. |
| What may break between betas? | Anything but data, and each break is announced | Promising a stable API now would freeze mistakes before anyone used it. Losing data is what people do not forgive. |
| Freeze by file or by generated SQL? | By the SQL's fingerprint, kept in the repo | A comment or a rename of a variable may change, what runs in the database may not. |
| Does an alpha tag freeze? | No | The docs promise nothing between alphas, and today's baselines are still rebuilt. |
| Alpha gate on every tag? | Yes, as its own job after `Publish` | It proves the parts nobody else does together: the published CLI, npm package, images and agent path. Inside `Fresh server check` it would hide which of the two failed. |
| The mobile step: emulator or test runner? | `flutter test` on the runner | It proves the published package resolves, compiles and talks to a real server. An emulator adds 10 minutes and flakiness for the platform code the package's own tests cover. |
| Which version is first? | `0.3.0-beta.1`, after a rehearsal `0.3.0-alpha.4` | The repo is at `0.3.0-dev`. Signing has never run for real, and a failed alpha costs nothing and freezes nothing. |
| How do the texts change? | A script the maintainer runs after the release | By hand, 20 files are easy to get half right. Before the release they would be untrue. |

**Blocking or not.** The test: would a careful stranger who follows the docs on a fresh server get stuck, lose data or be told something false?

| Open item | Decision |
|---|---|
| `Fresh server check` lacks required variables | Blocks: fixed (AC-8) |
| `orvano server` ignores the override file (feature 90) | Blocks: the docs tell people to use that file, and an upgrade removes what it adds. Fixed (AC-9) |
| Compose does not pass `ORVANO_DOMAIN_ROUTING_ADDRESSES` (feature 90) | Blocks people behind a load balancer: fixed (AC-10) |
| Issue 84, the Docker guard | Three of its four asks shipped with spec 0101; the fourth, allowed images only, is small: fixed (AC-11) |
| The local gate does not start | Fixed (AC-12) |
| API reference without field descriptions (feature 90) | Does not block: names and types are there. Known gap |
| CLI not signed for macOS and Windows (spec 0096) | Does not block: servers are Linux, and Homebrew, npm and Scoop work. Known gap |
| SR-07 (Medium, boundaries B11 and B12): a build never uses more than its caps | Does not block. Listed by its invariant |
| The first `Publish` would stop half way: the seven CLI packages do not exist on npm, and NuGet and winget are not set up | Blocks, and only the maintainer can do it: in the runbook, and a check refuses the tag until it is done (AC-19) |
| Live alpha gate on a fresh server (feature 41) | Part of the runbook, before the first beta |
| Docs site deploy (feature 90) | Does not block: links go to GitHub until it is up |
| Add user and other gaps of the Auth console | After the public release, the maintainer's decision |
| Rerun of a half finished stable `Publish` | Matters from the first stable release: feature 101 |

## Options considered

### Option 1: Prepare in the repo, prove on every release

Files, checks and one script here; every outside step in an ordered runbook.

**Pros**:
- Nothing is published or claimed before the maintainer decides.
- The next beta uses the same path.

**Cons**:
- The first tag is still the first real run of signing and of the new jobs, which is why the runbook rehearses with an alpha.

### Option 2: Documents only

Write the forms, the table and the runbook, and leave the known problems on a list.

**Pros**:
- Small and quick.

**Cons**:
- The first tag fails its own check, and the first upgrade with an override file removes services. The first reports would all be things we knew.

### Option 3: Wait for the docs site, code signing and a clean gap list

**Pros**:
- A smoother first impression.

**Cons**:
- Each waits on something outside the repo, and what a beta is for, finding what we do not know, starts later.

## Rationale

The beta's value is in reports about things we could not find ourselves, so everything we already know that stops a person is fixed first, and everything else is written down. That line decides Option 1 over 2 and 3.

The freeze is a check and not only a rule, because the habit until now was the opposite: rebuild the baseline. A contributor or an agent that follows yesterday's habit after the first beta would strand every server that installed it, and the server would only find out during an upgrade. The check costs seconds and reads only tags, so it turns itself on with the first beta and needs nobody to remember it.

One version for everything is a promise we can keep, since it is the only set that is ever tested together. It is strict for a beta; a wider promise can follow at v1.0, when the contract check of feature 101 can back it.

## Cross check

A second model read the draft against the repo on 2026-12-23 and found 15 points. All were applied: the readiness check (AC-19), the fingerprint list compared both ways, the full list of texts, the uploads by name, the Flutter step's details, the paths that start each check, exact pins in the templates and the advice for a bad release. One was softened: npm's `latest` for `orvano` stays under spec 0029's rule, and the runbook moves it by hand once, because a workflow publish can set only one tag and the docs use `next`.
