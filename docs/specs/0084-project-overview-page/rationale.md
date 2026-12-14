# 0084. Project overview page: rationale

## Context

The console's Overview page is a stub, so every way into a project (the project card, New project, the switcher) lands on Database instead (spec 0074, AC-19). The design spec puts requests, errors, users, storage, function runs, quick start snippets and the Connect your AI card on Overview, and health and usage on the Projects page cards (the `Projects` mockup: "Healthy" or "3 failed webhooks", then `Requests · 24h`, `Users`, `Storage`).

Orvano counts none of this per project today. The tenant log stream (spec 0065) writes one entry per request, but it drops entries past its per project limits and keeps them 7 days by default, so it cannot be counted. `functions.runs` is trimmed to 7 days, 1,000 per function and 20,000 per project, so a busy project's run count would be wrong. The OpenTelemetry meters are process wide and leave the process; nothing in Orvano can query them. Users and storage can be counted from their tables, and failing webhooks and domains from theirs, but every platform table sits behind the project wall (row level security on `orvano.project_id`), so any read across projects is one walled read per project.

The owner settled the product questions: windows of 24 hours and 7 days (hourly buckets kept 30 days), errors are 5xx answers only (the same rule as the log level, so the Logs link matches), users are the total plus those active in the window, and a project needs attention for failing webhooks, failing custom domains or a high error rate. The design spec also plans quotas enforced from "usage roll ups every minute", so whatever counts usage now becomes the base for that later.

## Options considered

### Option 1: Count at read time from existing tables and the log stream

`project_usage.get` counts `logs.entries` rows (requests, `level = error`), `functions.runs` rows, `auth.users` and `storage.files` when asked.

**Pros**:
- No new table, no new module, no background work.
- Always as fresh as the data.

**Cons**:
- Wrong numbers: the log stream drops entries past its limits and keeps them only `Logs:Retention`; runs are trimmed by count. A busy project, the one that needs the overview most, gets the most wrong figures.
- Expensive: counting a day of log entries or a million users on every page load, and once per card on the Projects page.

### Option 2: A Usage module with in memory counters, hourly rows and measured gauges (chosen)

Requests and runs are counted in memory where they happen and flushed additively into `usage.hours` every minute; users, storage and failing counts are measured every 5 minutes into `usage.gauges`; health is computed on read.

**Pros**:
- Exact enough and cheap: a memory add per request, one upsert per project per minute, constant cost reads.
- Survives restarts and several processes (additive upserts), and is the base for quotas.
- Each module still answers only for its own tables through a Contracts interface (DDD rule).

**Cons**:
- A new module and its pinned lists.
- Up to one flush interval lost on a crash, and gauges up to 5 minutes old.

### Option 3: Export metrics to a time series database and query it

Tag the OpenTelemetry meters with the project and run Prometheus (or similar) beside Orvano.

**Pros**:
- Standard tooling, rich queries and retention.

**Cons**:
- A new piece of infrastructure every self hoster must run and back up, against the stack's rule of Postgres only (spec 0001).
- High cardinality labels per project, and the console would need a second data path outside the public API.

### Option 4: Counters in the Projects module

The same as option 2, but the tables live in the `projects` schema.

**Pros**:
- No new module or Dockerfile restore entry.

**Cons**:
- Mixes metering into the bounded context that owns projects and members; quotas later would grow inside Projects too.

## Rationale

Option 2 is the only one that gives correct numbers for busy projects without new infrastructure. The log stream and the run history are deliberately lossy (limits, retention, trims), so option 1 fails exactly where the page matters. Option 3 breaks the stack's Postgres only rule for self hosters and adds a second, private data path to the console, which spec 0015 forbids (the console uses only the public API). Option 4 would work, but usage metering is its own language (windows, buckets, gauges, later quotas) and earns its own module under the project's DDD rule; the extra pinned list entries are a known, one time cost.

Inside option 2, the smaller calls:

- **Count only `client`, `server` and function call traffic.** The console polls (`realtime_stats.get` every 5 seconds, this page every 60), so counting `management` would make an idle project busy just by being looked at. Runner up: count everything with a split by surface, more columns for little value now.
- **Hourly buckets, summed by local day in the browser for 7 days.** One storage grain serves both windows, the server needs no time zone, and the browser groups by the viewer's own day. Runner up: daily rows by UTC day, wrong days for anyone far from UTC.
- **Gauges measured every 5 minutes into a row.** The Projects page needs users and storage for up to 100 projects at once; one small row per project keeps that constant, and 5 minutes is fresh enough for a dashboard. Runner up: live counts on the Overview only, two code paths with different freshness.
- **Health computed on read.** Stored health goes stale and hides threshold changes; the inputs are already in two small rows. Runner up: a `status` column written by the measure job.
- **Error rate over the current and previous hour bucket.** Buckets are hourly, so "the last hour" is at least the previous full hour plus what the current one holds; 100 requests and 5% avoid alarming a quiet project over one failure. Thresholds are settings so an operator can tune them.
- **`get_project_usage` as an MCP tool with `.AllowsAgents()`.** Counts are as harmless as `project.get_overview`, and the design spec's rule is that anything a person can see an agent can too. The list stays person only because it is instance level.
- **Real address and project ID in the snippets, never a key.** The app SDKs take only those two values, so a copied snippet works as is and shows nothing secret.

## References

Not requested (`REFERENCES_LEVEL` none).
