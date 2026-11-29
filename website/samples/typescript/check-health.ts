// Checks that your Orvano server is up.
// Run it with Node 26: ORVANO_URL=https://orvano.example.com node check-health.ts
const baseUrl = process.env.ORVANO_URL;
if (!baseUrl) {
  console.error(
    "Set ORVANO_URL to your server's address, for example https://orvano.example.com.",
  );
  process.exit(1);
}

const response = await fetch(new URL("/healthz", baseUrl));
if (!response.ok) {
  console.error(`Orvano answered ${response.status}. Check the server logs.`);
  process.exit(1);
}

const body = (await response.json()) as { status: string };
console.log(`Orvano is up: ${body.status}`);
