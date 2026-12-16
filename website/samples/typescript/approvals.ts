// Runs as a coding agent with an agent token: plans a migration that drops a column, applies it with a reason,
// and when it waits for a person's approval, polls the approval until someone decides. Run it with Node 26:
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... ORVANO_TOKEN=ora_... node approvals.ts
const url = process.env.ORVANO_URL;
const project = process.env.ORVANO_PROJECT;
const token = process.env.ORVANO_TOKEN;
if (!url || !project || !token) {
  console.error(
    "Set ORVANO_URL, ORVANO_PROJECT (the token's project) and ORVANO_TOKEN (an agent token with database.write) first.",
  );
  process.exit(1);
}

type Migration = {
  id: string;
  status: "planned" | "applied" | "expired";
  confirm: string[];
  version: number | null;
  pending_approval: {
    id: string;
    status: "pending";
    expires_at: string;
  } | null;
};

type Approval = {
  id: string;
  status: "pending" | "approved" | "rejected" | "voided" | "expired";
  title: string;
  note: string | null;
  void_reason: string | null;
};

type Problem = { code: string; detail: string; hint?: string };

async function call<T>(method: "GET" | "POST", path: string, body?: unknown) {
  const response = await fetch(new URL(path, url), {
    method,
    headers: {
      Authorization: `Bearer ${token}`,
      "Orvano-Project": project!,
      Accept: "application/json",
      ...(body === undefined
        ? {}
        : {
            "Content-Type": "application/json",
            // A retry with the same key answers the first result instead of running twice.
            "Idempotency-Key": crypto.randomUUID(),
          }),
    },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  if (!response.ok) {
    const problem = (await response.json()) as Problem;
    throw new Error(`${problem.code}: ${problem.detail} ${problem.hint ?? ""}`);
  }
  return (await response.json()) as T;
}

// 1. Plan the change. A drop lists its names in confirm.
const plan = await call<Migration>("POST", "/v1/db/default/migrations", {
  description: "Drop recipes.legacy_slug",
  operations: [
    { type: "drop_column", table: "recipes", column: "legacy_slug" },
  ],
});

// 2. Apply it with the same names and a reason the person will read.
const applied = await call<Migration>(
  "POST",
  `/v1/db/default/migrations/${plan.id}/apply`,
  {
    confirm: plan.confirm,
    reason: "Slugs are generated IDs now, so the old column is unused.",
  },
);

if (applied.pending_approval === null) {
  console.log(`Applied ${applied.id}, schema version ${applied.version}.`);
  process.exit(0);
}

// 3. It waits for a person: poll the approval, gently, until it is decided or ends.
const approvalId = applied.pending_approval.id;
console.log(
  `Waiting for a person to approve ${approvalId} (until ${applied.pending_approval.expires_at}).`,
);
let approval: Approval;
do {
  await new Promise((resolve) => setTimeout(resolve, 15_000));
  approval = await call<Approval>("GET", `/v1/approvals/${approvalId}`);
} while (approval.status === "pending");

switch (approval.status) {
  case "approved":
    console.log(`Approved: ${approval.title} ran.`);
    break;
  case "rejected":
    console.log(`Rejected${approval.note ? `: ${approval.note}` : "."}`);
    break;
  case "voided":
    // The plan went stale, changed, or this token lost its rights. Plan again if the change is still needed.
    console.log(`Voided (${approval.void_reason}). Nothing ran.`);
    break;
  case "expired":
    console.log("Nobody decided in time. Nothing ran.");
    break;
}
