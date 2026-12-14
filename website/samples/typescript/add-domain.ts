// Adds a custom domain to a site, prints the DNS records to make, then verifies it once you made them, the way
// `orvano domains create` and `orvano domains verify` do. Domains take a member's CLI login token (orl_..., from
// `orvano login`) in this release:
//   ORVANO_URL=https://orvano.example.com ORVANO_TOKEN=orl_... ORVANO_PROJECT=prj_... node add-domain.ts shop.example.com shop
//   ORVANO_URL=... ORVANO_TOKEN=... ORVANO_PROJECT=... node add-domain.ts shop.example.com --verify

type Domain = {
  id: string;
  domain: string;
  url: string;
  status: "pending" | "verified";
  active: boolean;
  verification: {
    record_name: string;
    record_type: "TXT";
    record_value: string;
    checked_at: string | null;
    result:
      "verified" | "record_missing" | "dns_error" | "held_elsewhere" | null;
    next_check_at: string | null;
  };
  routing: { record_type: "CNAME" | "A" | "AAAA"; record_value: string }[];
};

type Problem = { code: string; detail: string; hint: string };

const url = process.env.ORVANO_URL;
const token = process.env.ORVANO_TOKEN;
const project = process.env.ORVANO_PROJECT;
const [name, siteOrFlag] = process.argv.slice(2);
if (!url || !token || !project || !name) {
  console.error(
    "Set ORVANO_URL, ORVANO_TOKEN and ORVANO_PROJECT, then pass the domain and a site name (or --verify).",
  );
  process.exit(2);
}

async function call(path: string, init: RequestInit = {}): Promise<Domain> {
  const response = await fetch(`${url}/v1/domains${path}`, {
    ...init,
    headers: {
      Authorization: `Bearer ${token}`,
      "Orvano-Project": project!,
      "Content-Type": "application/json",
      Accept: "application/json",
      ...init.headers,
    },
  });
  if (!response.ok) {
    // For example domain.already_added (409), domain.reserved (422) for the server's own names, or
    // domain.verify_too_soon (429) with a Retry-After header.
    const problem = (await response.json()) as Problem;
    throw new Error(`${problem.code}: ${problem.detail} ${problem.hint}`);
  }
  return (await response.json()) as Domain;
}

if (siteOrFlag === "--verify") {
  const checked = await call(`/${encodeURIComponent(name)}/verify`, {
    method: "POST",
  });
  console.log(
    `${checked.domain}: ${checked.status} (${checked.verification.result}).`,
  );
  if (checked.active) console.log(`Serving at ${checked.url}`);
  process.exit(checked.status === "verified" ? 0 : 1);
}

const added = await call("", {
  method: "POST",
  headers: { "Idempotency-Key": crypto.randomUUID() },
  body: JSON.stringify({
    domain: name,
    target: siteOrFlag ? { site: siteOrFlag } : undefined,
  }),
});

const { verification: v } = added;
console.log(
  `Added ${added.domain} (${added.id}). Make these DNS records, then run this again with --verify:`,
);
console.log(`  ${v.record_name}  ${v.record_type}  "${v.record_value}"`);
// A CNAME for a name like shop.example.com; an apex name (example.com) takes the A and AAAA records instead, when the
// server lists them.
for (const record of added.routing)
  console.log(
    `  ${added.domain}  ${record.record_type}  ${record.record_value}`,
  );
