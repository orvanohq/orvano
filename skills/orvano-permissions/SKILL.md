---
name: orvano-permissions
description: Use when you decide who may read, create, update or delete an Orvano table's rows or a bucket's files, or who may join and send in realtime rooms. Sets table rules through a set_rules migration, bucket rules on the bucket and room rules by prefix, and tests them as a real user.
license: MIT
compatibility: Needs an Orvano server, CLI and SDKs from the same release. An installed copy names that release in metadata.orvano-version.
---

# Set permission rules

Every table and every bucket has four rules: who may `read`, `create`, `update` and `delete`. Each rule is a list of principals, such as `["owner", "label:admin"]`, and a caller who matches any one of them is allowed. Orvano compiles table rules into Postgres row level security, so a row a caller may not read is simply not there for them. Realtime rooms have their own `join` and `send` rules by room prefix.

The default is closed: a new table and a new bucket have four empty lists, so app users and guests can do nothing with them until you set rules.

## When to use

- You created a table or bucket and the app must reach it.
- An app user gets empty lists, `404` `db.table_not_found` or `404` `storage.bucket_not_found` where they should see data.
- Users must see only their own rows or files, or a label (staff, pro) must open more.
- Presence or broadcast rooms must be open to guests, or closed to some users.

Use `orvano-schema-design` to create the tables first, `orvano-storage-uploads` for buckets, uploads and signed links, and `orvano-realtime` for the channels that the same read rules filter.

## Principals

| Principal | Matches |
| --- | --- |
| `any` | Every caller, signed in or not |
| `guests` | A caller with no app user: a signed out visitor, or an agent token without the `admin` scope |
| `users` | Any signed in app user |
| `owner` | The user whose ID is in the row's or file's `owner_id`; a row with no owner matches no one. In a room rule, a user whose own `usr_` ID is one of the room's segments |
| `user:usr_…` | One app user, by ID |
| `label:<label>` | A user who holds that label right now |

A list holds at most 50 principals. An empty list allows nobody. `users` is as open as sign up: if anyone may sign up, anyone may become a user. Labels count on the very next request, even with an older access token.

Who rules apply to:

| Caller | Rules |
| --- | --- |
| An app user with an access token | Applied, as that user with their labels |
| A guest (no credential) | Applied, as `guests` |
| An agent token without `admin` | Applied, as `guests` |
| A server key (`ork_`) | Skipped: its scopes are the only limit |
| A console member | Skipped: their role is the only limit |
| An agent token with `admin` | Skipped |

## Owners

`owner_id` is set when a row or file is created: to the signed in user who creates it, or to no one for a guest or an agent.

- `create: ["owner"]` lets a signed in user create rows they own; `create: ["users"]` also lets them create rows with no owner.
- A create that names another user as owner is refused, and an update that changes a row's `owner_id` is refused under rules. Only your server code, with a key, may move a row to another owner.
- `update` and `delete` need something in `read`: a caller only changes what they can see. A plan that breaks this is refused with the entry `needs_read`.

## Table rules

Rules change only through a migration with a `set_rules` operation, so the SQL and the warnings show before anything changes:

```json
{
  "type": "set_rules",
  "table": "posts",
  "rules": {
    "read": ["any"],
    "create": ["users"],
    "update": ["owner", "label:admin"],
    "delete": ["owner", "label:admin"]
  }
}
```

Each action is optional: a list you leave out (or `null`) keeps its value, and `[]` empties it. The plan answers all four lists as they will be.

With MCP:

1. Call `describe_schema` to read each table's current `rules`.
2. Call `set_table_permissions` with the table and any of `read`, `create`, `update` and `delete`. It only plans: the answer is a migration (`mig_`) with one `set_rules` operation and its warnings.
3. Read the warnings. `exposes` means an action gained `any` or `guests`; `breaking` means callers lose access. Tell the person about both.
4. Call `apply_migration` with the ID. A token without `admin` never applies a rules change itself: the answer is the plan, still planned, with a `pending_approval`. Send a `reason`, tell the person to approve it on the Approvals page, and poll `list_pending_approvals`.

With the CLI, put the `set_rules` operation in a migration file and apply it like any other (see `orvano-schema-design`):

```bash
orvano db migrate new open_posts
orvano db migrate up --dry-run
orvano db migrate up --yes
```

Show the person what the dry run prints, who may read and write each table above all, and add `--yes` only once they agree. The CLI cannot ask when you run it.

`orvano db tables plan-rules` plans the same change from flags, and the plan then waits on the console's Migrations page for a developer or admin to apply:

```bash
orvano db tables plan-rules posts --read any --create users --update owner --update label:admin --delete owner --delete label:admin
```

## SDK calls

Rules are a project setting, not app code: no app SDK call changes them. The samples below run in the console's own page with a member's session, which is how a member's tool or script reaches the same endpoints. An agent uses the MCP tools above instead.

A rules plan and apply, with the warnings printed before the apply:

<!-- sample: typescript/set-table-rules.ts -->
```ts
// Sets who may read, create, update and delete the rows of a table, as a migration you plan, read and apply.
// It runs in the browser on your Orvano console's own address, signed in as a developer or admin, where the session cookie is sent.
const project = "prj_01jf8k2m4q0000000000000000";

type Warning = {
  operation: number;
  kind: "destructive" | "breaking" | "may_fail" | "locks" | "exposes";
  target: string;
  message: string;
};

type Migration = {
  id: string;
  sql: string[];
  warnings: Warning[];
  version: number | null;
};

type Problem = { code: string; detail: string; hint: string };

// A change made with the console session needs its CSRF token, read from the session.
async function csrfToken(): Promise<string> {
  const response = await fetch("/v1/account/session", {
    credentials: "same-origin",
    headers: { Accept: "application/json" },
  });
  const session = (await response.json()) as { csrf_token: string };
  return session.csrf_token;
}

async function post(path: string, body: unknown): Promise<Migration> {
  const response = await fetch(path, {
    method: "POST",
    credentials: "same-origin",
    headers: {
      Accept: "application/json",
      "Content-Type": "application/json",
      "Orvano-Project": project,
      "Orvano-Csrf": await csrfToken(),
      "Idempotency-Key": crypto.randomUUID(),
    },
    body: JSON.stringify(body),
  });
  if (!response.ok) {
    const problem = (await response.json()) as Problem;
    throw new Error(`${problem.code}: ${problem.detail} ${problem.hint}`);
  }

  return (await response.json()) as Migration;
}

// Anyone may read posts, signed in users may write them, and only the author
// (or a user labelled admin) may change or delete one.
const plan = await post("/v1/db/default/migrations", {
  description: "Open posts for reading",
  operations: [
    {
      type: "set_rules",
      table: "posts",
      rules: {
        read: ["any"],
        create: ["users"],
        update: ["owner", "label:admin"],
        delete: ["owner", "label:admin"],
      },
    },
  ],
});

// Opening a table to everyone is never silent: the plan says so before you apply.
for (const warning of plan.warnings) {
  console.log(`${warning.kind} on ${warning.target}: ${warning.message}`);
}

const applied = await post(`/v1/db/default/migrations/${plan.id}/apply`, {});
console.log(`The rules are live at schema version ${applied.version}`);
```

What to take from it: rules are a plan you read and then apply, never a direct write, and opening a table to `any` is never silent.

Bucket rules are set on the bucket itself, when you create it or with a `PATCH` later:

<!-- sample: typescript/set-bucket-rules.ts -->
```ts
// Makes a bucket where each signed in user keeps private files: users may upload, and only a file's owner may read,
// replace, change or delete it. It runs in the browser on your Orvano console's own address, signed in as a developer
// or admin, where the session cookie is sent.
const project = "prj_01jf8k2m4q0000000000000000";

type BucketRules = {
  read: string[];
  create: string[];
  update: string[];
  delete: string[];
};

type Bucket = { name: string; public: boolean; rules: BucketRules };

type Problem = { code: string; detail: string; hint: string };

// A change made with the console session needs its CSRF token, read from the session.
async function csrfToken(): Promise<string> {
  const response = await fetch("/v1/account/session", {
    credentials: "same-origin",
    headers: { Accept: "application/json" },
  });
  const session = (await response.json()) as { csrf_token: string };
  return session.csrf_token;
}

async function send(
  method: "POST" | "PATCH",
  path: string,
  body: unknown,
): Promise<Bucket> {
  const response = await fetch(path, {
    method,
    credentials: "same-origin",
    headers: {
      Accept: "application/json",
      "Content-Type": "application/json",
      "Orvano-Project": project,
      "Orvano-Csrf": await csrfToken(),
      "Idempotency-Key": crypto.randomUUID(),
    },
    body: JSON.stringify(body),
  });
  if (!response.ok) {
    const problem = (await response.json()) as Problem;
    throw new Error(`${problem.code}: ${problem.detail} ${problem.hint}`);
  }

  return (await response.json()) as Bucket;
}

const bucket = await send("POST", "/v1/storage/buckets", {
  name: "documents",
  max_file_size: 10 * 1024 * 1024,
  rules: {
    read: ["owner"],
    create: ["users"],
    update: ["owner"],
    delete: ["owner"],
  },
});
console.log(`${bucket.name}: read ${bucket.rules.read.join(", ")}`);

// Later, let a support team read every file too. A list you leave out keeps its value.
const changed = await send("PATCH", "/v1/storage/buckets/documents", {
  rules: { read: ["owner", "label:support"] },
});
console.log(`${changed.name}: read ${changed.rules.read.join(", ")}`);
```

- `read` lets a caller list, get, download and sign links to files; `create` uploads; `update` renames, changes metadata or owner, and replaces bytes; `delete` deletes.
- In a `PATCH`, a list you leave out keeps its value and `[]` empties it. The change counts on the next request.
- With MCP, `create_bucket` takes `rules`, but an agent token without `admin` may not send `rules` or `public` (`403` `agent.approval_required`): ask the person to set them in the console or with the CLI, which reads the rules from a JSON file:

```bash
orvano storage buckets update documents --rules @documents-rules.json
```

In `orvano.json`, a bucket's `rules` sit under storage.buckets and room rules under realtime.rooms; `orvano plan` and `orvano apply` change them, and an agent's apply leaves every rules change for a person.

## Room rules

A room rule says who may `join` the presence and broadcast rooms under a prefix and who may `send` in them. The rule whose prefix matches the most leading segments wins (a rule for chat.staff wins over one for `chat` in the room chat.staff.lead), then `*`. With no matching rule and no `*` rule, both lists are `["users"]`: signed in users may join and send, guests may not.

```bash
orvano realtime rules list
orvano realtime rules create lobby --join any --send users
orvano realtime rules update chat.staff --join label:staff --send label:staff
orvano realtime rules delete lobby
```

The MCP tools are `list_room_rules`, `create_room_rule`, `update_room_rule` and `delete_room_rule`; changing a rule needs the `admin` scope, and without it the answer is `agent.approval_required`, so a person makes the change. Everyone who may join a room sees its members' user IDs, so think twice before letting `any` or `guests` join a room signed in users share. `owner` on `dm` lets user A join `dm.usr_A.usr_B` before B does; for a room only two given users may enter, use `user:` rules.

## Test rules as a user

The console table editor, a server key and an `admin` agent token all skip rules, so they prove nothing. Test as the callers the rules name:

- As a guest: an agent token without `admin` reads as a guest, so `query_rows` shows exactly what guests see.
- As a user: `create_test_user` (MCP) makes a real user with an email and `labels` (giving labels needs the agent token's `admin` scope); label it `test`. Sign in as that user through the app's own sign in method, then read and write as the app does.
- Try the rows a user must not reach too: another user's row should be missing, not forbidden.

For more, read `get_doc database/permissions`, `get_doc storage/permissions` and `get_doc realtime/room-rules`.

## Common mistakes

- Using a server key (`ork_`) or an `admin` agent token in app code to get past empty answers. Set rules instead; app code holds only the URL and project ID.
- Leaving a new table or bucket with no rules. It is closed to every app user and guest, and looks missing to them.
- Opening a table with `any` or `guests` when you meant signed in users. The plan warns `exposes`; read it and tell the person.
- Setting `update` or `delete` while `read` is empty: the plan refuses it with `needs_read`.
- Writing a principal in another case or with a quote (`Users`, `label:"pro"`): `400` `request.validation_failed` naming it.
- Expecting `owner` to work on rows created by a server key or a guest: they have no owner unless the key set `owner_id`.
- Keeping a unique index on a value that must stay secret: a create with a taken value fails, which reveals that the value exists even in a row the caller cannot read.
- Retrying or working around a `pending_approval` or `agent.approval_required`. A person decides rules; tell them what to approve.
- Testing rules in the console or with a key, which skip them.

## Before you finish

- [ ] Every table and bucket the app uses has rules set, and each `update` and `delete` rule has a matching `read`.
- [ ] Every `exposes` or `breaking` warning was reported to the person, and any rules plan waiting for approval was named to them.
- [ ] The rules were tested as a guest and as a signed in test user, including a row or file the user must not reach.
- [ ] Room rules exist for any room guests must join, or that only some users may enter.
- [ ] No server key, agent token or secret is in app code or committed files.
- [ ] The app builds and its own tests pass.
