// Runs as a coding agent with an agent token: reads its own token, lists the audit events it caused, then revokes
// itself when the work is done. Run it with Node 26:
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... ORVANO_TOKEN=ora_... node agent-token.ts
import { createAdminClient } from "orvano/server";

const url = process.env.ORVANO_URL;
const project = process.env.ORVANO_PROJECT;
const agentToken = process.env.ORVANO_TOKEN;
if (!url || !project || !agentToken) {
  console.error(
    "Set ORVANO_URL, ORVANO_PROJECT (the token's project) and ORVANO_TOKEN (an agent token, ora_...) first.",
  );
  process.exit(1);
}

// An agent token works in one project only. A different ORVANO_PROJECT answers 403 project.mismatch.
const agent = createAdminClient({ url, project, agentToken });

const self = await agent.agentToken.getCurrent();
console.log(`Agent ${self.name} (${self.id}) in project ${self.project.name}`);
console.log(
  `Scopes: ${self.scopes.join(", ")}${self.dry_run_only ? ", dry run only" : ""}`,
);
console.log(
  `Issued by ${self.issued_by.name ?? self.issued_by.id}, ends at ${self.expires_at}`,
);

// The audit log, limited to what this token did, newest first.
for await (const event of agent.agentToken.listAuditEventsAll()) {
  console.log(
    `${event.occurred_at} ${event.action} ${event.target.type} ${event.target.id ?? ""}`,
  );
}

// Done: revoke the token so nobody can use it again.
await agent.agentToken.revokeCurrent();
console.log("Revoked the token.");
