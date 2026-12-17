// Asks your Orvano server whether a newer release is out, as the console's Updates section does, and prints the two
// commands that upgrade to it. Sign in as an admin with `orvano login` first, then run it with Node 26:
//   ORVANO_URL=https://orvano.example.com ORVANO_TOKEN=orl_... node update-status.ts
// It calls update.get_status with fetch; @orvano/management calls the same endpoint (update.getStatus), and
// `orvano updates status --json` prints the same answer. It exits with 1 while an update is available, so a
// monitoring job can alert on it.
const baseUrl = process.env.ORVANO_URL;
const token = process.env.ORVANO_TOKEN;
if (!baseUrl || !token) {
  console.error("Set ORVANO_URL and ORVANO_TOKEN first.");
  process.exit(1);
}

// The answer of GET /v1/updates/status (the API's UpdateStatusReport).
type UpdateStatusReport = {
  current_version: string;
  check: "on" | "off";
  status: "update_available" | "up_to_date" | "unknown";
  reason: string | null;
  checked_at: string | null;
  last_error: string | null;
  latest: {
    version: string;
    published_at: string | null;
    prerelease: boolean;
    release_url: string;
  } | null;
  upgrade_commands: string[];
};

// max_age=3600 reuses the server's last check when it is under an hour old; 0 asks it to check now.
const response = await fetch(
  new URL("/v1/updates/status?max_age=3600", baseUrl),
  {
    headers: { Authorization: `Bearer ${token}` },
  },
);
if (!response.ok) {
  console.error(
    `update.get_status answered ${response.status}: ${await response.text()}`,
  );
  process.exit(1);
}
const report = (await response.json()) as UpdateStatusReport;

console.log(`This server runs Orvano ${report.current_version}.`);
if (report.status === "update_available" && report.latest) {
  console.log(
    `Orvano ${report.latest.version} is out: ${report.latest.release_url}`,
  );
  console.log("Run these on the server, in order:");
  for (const command of report.upgrade_commands) {
    console.log(`  ${command}`);
  }
  process.exitCode = 1;
} else if (report.status === "up_to_date") {
  console.log(`It is up to date (checked ${report.checked_at}).`);
} else {
  console.log(
    `The server does not know yet (${report.reason}${report.last_error ? `, ${report.last_error}` : ""}).`,
  );
}
