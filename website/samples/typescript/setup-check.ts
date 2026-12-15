// Runs the setup check of the Orvano server you are signed in to, the same checks the console's Setup check page
// shows, and prints every row that needs attention with its fix. Sign in as an admin with `orvano login` first, then
// run it with Node 26:  node setup-check.ts
// It exits with 1 while a required check needs attention, so a deploy script can wait on it.
import { execFileSync } from "node:child_process";

// The answer of `orvano setup check --json` (the API's `SetupCheckReport`).
type SetupCheckReport = {
  checked_at: string;
  required: number;
  passed: number;
  checks: {
    id: string;
    required: boolean;
    status: "passed" | "attention" | "optional";
    reason: string;
    detail: string;
    records: { name: string; type: string; value: string }[];
  }[];
};

// --max-age 0 runs every check again instead of reusing an answer up to 15 seconds old.
const report = JSON.parse(
  execFileSync("orvano", ["setup", "check", "--max-age", "0", "--json"], {
    encoding: "utf8",
  }),
) as SetupCheckReport;

console.log(
  `${report.passed} of ${report.required} required checks passed at ${report.checked_at}`,
);
for (const check of report.checks) {
  if (check.status === "passed") {
    continue;
  }
  console.log(`\n${check.id} (${check.status}, ${check.reason})`);
  console.log(`  ${check.detail}`);
  for (const record of check.records) {
    console.log(`  Add: ${record.name}  ${record.type}  ${record.value}`);
  }
  console.log(
    `  How to fix: https://orvano.dev/docs/start/setup-check/#${check.id.replaceAll("_", "-")}`,
  );
}

if (report.passed < report.required) {
  process.exitCode = 1;
}
