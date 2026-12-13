# 0066. GitHub App and push deploys: rationale

## Context

The design spec promises GitHub deploys for functions (and later sites): "the console's setup wizard creates a GitHub App for this instance through GitHub's app-manifest flow (one click, no shared Orvano app). Link a repo, branch and folder to a function; a push triggers a build." It also says an instance GitHub cannot reach uses CLI deploys from CI instead. Specs 0055 and 0060 already give a function a checked build path (an upload unpacked by `SourcePackage`, built in the sandbox, deployed on success with `deploy=true`), so the open question is how a push becomes that same build, safely.

The forces are mostly about trust. The App's private key can read every repository the App is installed on; its webhook secret is what makes a delivery believable; GitHub's manifest flow puts a one time code in a browser redirect that, exchanged by anyone, yields the key. The webhook endpoint must take requests from the whole internet. Every outbound call must pass the outbound guard of spec 0057, and nothing secret may reach a log, event, audit row or URL. The build must stay exactly as sealed off as an upload's (spec 0055, AC-11).

There are also operational forces. Self hosters run behind home routers, corporate firewalls and `localhost`; for them a webhook never arrives, and the product must say so instead of failing silently. Monorepos link several functions to one repository. GitHub does not retry failed deliveries on its own and reuses a delivery's ID when a person redelivers it. Sites (M8) will need the same App for their own deploys and pull request previews.

Orvano runs one organization per instance (spec 0010), so the App is an instance setting, while links belong to project functions behind the project wall. Modules talk only through `Orvano.Contracts` and events, and until v1.0 each schema keeps one baseline migration.

## Options considered

### Option A: per instance App through the manifest flow, push webhooks, source fetched by Orvano with a narrowed token (chosen)

The admin creates the App from the console; GitHub sends pushes to `/github/webhook`; Orvano verifies, finds links, downloads the commit's archive with a one repository, read only installation token, and builds it like an upload with `deploy=true`.

**Pros**:
- Matches the design spec exactly: one click, no shared app, push triggers a build.
- One build path: the archive is unpacked by the same checked code as uploads, and the executor sees no difference.
- Least privilege per operation: the App asks only for `contents: read` and `metadata: read`, and each token is narrowed to one repository.
- Reusable by Sites through two Contracts interfaces.

**Cons**:
- Needs GitHub to reach the instance; firewalled instances get nothing from it.
- A public, unauthenticated endpoint to harden (size, rate, signature, replay).
- Holds a private key that reads every installed repository.

### Option B: poll GitHub for branch heads instead of receiving webhooks

The same App, but a scheduled job asks GitHub for each linked branch's head every minute or so and builds when it moves.

**Pros**:
- Works behind firewalls, since only outbound calls are made.
- No public webhook endpoint and no signature or replay handling.

**Cons**:
- A deploy waits up to the poll interval, and every link costs API calls whether or not anything changed, which eats the installation's rate limit as links grow.
- Still needs the manifest flow's redirect back to the instance, which a firewalled browser session can do but a `localhost` App URL makes awkward.
- Departs from the design spec's push trigger and its stated CI fallback.

### Option C: CI only, with no GitHub App

Orvano ships a documented GitHub Actions workflow that runs `orvano functions deploy` with an agent token; no App, no webhook.

**Pros**:
- Smallest surface: nothing new on the server, works everywhere CI can reach the instance.
- Uses the existing CLI and agent tokens.

**Cons**:
- Every repository needs a workflow file and a stored token, which is the opposite of one click.
- Does not meet the scope row (a console wizard and links) and gives Sites nothing to reuse.
- The token in CI can deploy anything in the project, not just the linked folder.

### Option D: a user's OAuth token or a personal access token instead of an App

Orvano asks a developer to connect their GitHub account (or paste a token) and uses it to fetch source and register repository webhooks.

**Pros**:
- Familiar to developers; no App to create.

**Cons**:
- Ties deploys to one person's account; when they leave, deploys break.
- Classic tokens and OAuth scopes are coarse (`repo` reads and writes every repository the person can see).
- Needs one webhook per repository, each with its own secret.

## Rationale

Option A is the only one that meets the design spec's promise and the scope row, and it is also the safest of the push options: the App's permissions are read only, each token is narrowed to the one repository and the one permission an operation needs, and the source goes through the code that already defends uploads. Its one real weakness, firewalled instances, is exactly the case the design spec hands to CI deploys, so the spec makes that path explicit: the console checks the public URL before the wizard, asks GitHub how its deliveries went afterwards, and links the CI workflow whenever either looks bad. Option C survives as that documented fallback rather than as the product.

Inside Option A, four smaller calls shape the build:

- **A new `GitHub` module, links owned by Functions.** The App, the webhook and the source fetch are an integration both Functions and Sites use, so they get their own bounded context instead of living inside Functions (runner up: a `GitHub/` folder in Functions, which would force Sites to reach into Functions later). Links stay with what they link, so a function delete cascades them and the project wall covers them; the cross project lookup a push needs goes through one security definer function on an allow list, the same pattern as `find_api_key`.
- **Push routing by interface call in the delivery's transaction, not by event.** The receiver records the delivery and calls each `IGitHubPushTarget`, which only enqueues jobs, in one transaction: a delivery is either fully routed or not recorded, so GitHub's failure status stays honest (runner up: a `github.push` event, which would put commit file lists in the event log and an audit row on every push).
- **Live installation and repository lists.** GitHub is the source of truth, installation changes need no webhook handling, and links survive removing and making the App again because they name repositories by ID (runner up: mirroring installations from `installation` webhooks, which adds tables, events and drift).
- **Order by push time, failures as builds.** Jobs can run out of order after retries, so a push older than one already built never builds; a fetch that fails for good becomes a `failed` build with a reason, so a developer sees in the builds list why a push did not deploy (runner up: only a log line, which nobody reads).

Three product questions the design spec leaves open are settled conservatively and recorded as Follow-up: github.com only (GitHub Enterprise Server later), no status reported back to GitHub yet (it needs a write permission), and any developer may link any repository the admin's installation selected (the admin's choice on GitHub is the boundary, as there is one organization per instance).
