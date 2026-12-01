// Asks a new Orvano server whether it has its admin yet.
// Run it with Node 26: ORVANO_URL=https://orvano.example.com node setup-status.ts
const baseUrl = process.env.ORVANO_URL;
if (!baseUrl) {
  console.error(
    "Set ORVANO_URL to your server's address, for example https://orvano.example.com.",
  );
  process.exit(1);
}

const response = await fetch(new URL("/v1/setup", baseUrl));
if (!response.ok) {
  console.error(`Orvano answered ${response.status}. Check the server logs.`);
  process.exit(1);
}

const body = (await response.json()) as { claimed: boolean };
console.log(
  body.claimed
    ? "This instance has its admin. Sign in at /console/sign-in/."
    : "This instance is not set up yet. Open /console/setup/ and enter the setup token from the logs.",
);
