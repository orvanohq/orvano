// Reads an Orvano ID and tells you what kind of record it names.
// Run it with Node 26: node parse-id.ts prj_01jf3m9x8y7w6v5t4s3r2q1p0n
const kinds: Record<string, string> = {
  org: "organization",
  acc: "account",
  mem: "member",
  prj: "project",
  plt: "platform",
  key: "API key",
  agt: "agent token",
  usr: "user",
  aud: "audit event",
  evt: "event",
  req: "request",
  job: "job",
  sch: "schedule",
};

// 26 characters of lowercase Crockford base32. The first one is 0 to 7.
const suffixPattern = /^[0-7][0-9a-hjkmnp-tv-z]{25}$/;

const id = process.argv[2];
if (!id) {
  console.error(
    "Pass an ID, for example: node parse-id.ts prj_01jf3m9x8y7w6v5t4s3r2q1p0n",
  );
  process.exit(1);
}

const [prefix, suffix, extra] = id.split("_");
const kind = prefix === undefined ? undefined : kinds[prefix];

if (prefix === "ork" || prefix === "ora") {
  console.error(
    "That looks like a secret, not an ID. Never paste a key or token where an ID belongs.",
  );
  process.exit(1);
}

if (
  kind === undefined ||
  suffix === undefined ||
  extra !== undefined ||
  !suffixPattern.test(suffix)
) {
  console.error(
    "That is not an Orvano ID: expect three letters, an underscore, then 26 lowercase letters and digits.",
  );
  process.exit(1);
}

console.log(`${id} is a ${kind} ID.`);
