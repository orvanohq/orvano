// Prints how the project this folder is linked to is doing: requests, errors, function runs, users, storage and its
// health for the last 7 days, the same numbers the console's Overview shows. Sign in with `orvano login` and link the
// folder with `orvano link` first, then run it with Node 26:  node project-usage.ts
import { execFileSync } from "node:child_process";

// The answer of `orvano usage --json` (the API's `ProjectUsage`).
type ProjectUsage = {
  window: "24h" | "7d";
  since: string;
  until: string;
  requests: number;
  errors: number;
  function_runs: number;
  function_failures: number;
  hours: { at: string; requests: number; errors: number }[];
  users: { total: number; active: number } | null;
  storage: { bytes: number; files: number } | null;
  health: {
    status: "healthy" | "attention";
    issues: { kind: string; count: number; requests: number | null }[];
  };
  measured_at: string | null;
};

const usage = JSON.parse(
  execFileSync("orvano", ["usage", "--window", "7d", "--json"], {
    encoding: "utf8",
  }),
) as ProjectUsage;

const share =
  usage.requests > 0
    ? ` (${((usage.errors / usage.requests) * 100).toFixed(1)}%)`
    : "";
console.log(`From ${usage.since} to about ${usage.until}:`);
console.log(`  ${usage.requests} requests, ${usage.errors} errors${share}`);
console.log(
  `  ${usage.function_runs} function runs, ${usage.function_failures} failed`,
);
// Users and storage are measured every 5 minutes; null means not measured yet.
console.log(
  usage.users
    ? `  ${usage.users.total} users, ${usage.users.active} active in the window`
    : "  Users not counted yet",
);
console.log(
  usage.storage
    ? `  ${usage.storage.bytes} bytes in ${usage.storage.files} files`
    : "  Storage not counted yet",
);

// The busiest hour of the window.
const busiest = usage.hours.reduce((top, hour) =>
  hour.requests > top.requests ? hour : top,
);
console.log(`Busiest hour: ${busiest.at} with ${busiest.requests} requests`);

if (usage.health.status === "healthy") {
  console.log("Healthy");
}
for (const issue of usage.health.issues) {
  console.log(
    issue.kind === "error_rate"
      ? `Attention: ${issue.count} errors in ${issue.requests} requests over the last two hours`
      : `Attention: ${issue.count} ${issue.kind.replaceAll("_", " ")}`,
  );
}
