// Checks a server key: who it is, which scopes it holds and when it expires.
// Run it on your server with Node 26:
// ORVANO_URL=https://orvano.example.com ORVANO_API_KEY=ork_... node check-api-key.ts
const baseUrl = process.env.ORVANO_URL;
const apiKey = process.env.ORVANO_API_KEY;
if (!baseUrl || !apiKey) {
  console.error(
    "Set ORVANO_URL to your server's address and ORVANO_API_KEY to a server key.",
  );
  process.exit(1);
}

type ApiKey = {
  id: string;
  project_id: string;
  name: string;
  scopes: string[];
  expires_at: string | null;
};

type Problem = { code: string; detail: string; hint: string };

// A key always acts in its own project, so no Orvano-Project header is needed.
const response = await fetch(new URL("/v1/api_key", baseUrl), {
  headers: { Authorization: `Bearer ${apiKey}` },
});

if (!response.ok) {
  const problem = (await response.json()) as Problem;
  // api_key.invalid, api_key.revoked or api_key.expired: the hint says what to do.
  console.error(`${problem.code}: ${problem.detail} ${problem.hint}`);
  process.exit(1);
}

const key = (await response.json()) as ApiKey;
console.log(`Key ${key.name} (${key.id}) of project ${key.project_id}`);
console.log(`Scopes: ${key.scopes.join(", ")}`);
console.log(key.expires_at ? `Expires at ${key.expires_at}` : "Never expires");
