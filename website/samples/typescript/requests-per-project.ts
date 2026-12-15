// Prints how many requests each project got since orvano started, from its Prometheus metrics.
// Run it with Node 26 on a machine that reaches the metrics port, such as a container on the edge network:
// ORVANO_METRICS_URL=http://orvano:9464/metrics node requests-per-project.ts
const metricsUrl = process.env.ORVANO_METRICS_URL;
if (!metricsUrl) {
  console.error(
    "Set ORVANO_METRICS_URL to the metrics address, for example http://orvano:9464/metrics.",
  );
  process.exit(1);
}

const response = await fetch(metricsUrl);
if (!response.ok) {
  console.error(
    `The metrics port answered ${response.status}. Is ORVANO_METRICS_ENABLED=true?`,
  );
  process.exit(1);
}

// One line per series: name{label="value",...} count
const series = /^http_server_request_duration_seconds_count\{(.*)\} (\S+)$/;
const project = /orvano_project_id="([^"]+)"/;
const counts = new Map<string, number>();
for (const line of (await response.text()).split("\n")) {
  const [, labels, value] = series.exec(line) ?? [];
  if (labels === undefined || value === undefined) {
    continue;
  }

  const id = project.exec(labels)?.[1] ?? "(no project)";
  counts.set(id, (counts.get(id) ?? 0) + Number(value));
}

for (const [id, count] of [...counts].sort((a, b) => b[1] - a[1])) {
  console.log(`${id}\t${count}`);
}
