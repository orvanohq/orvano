// Fetches the contract of your Orvano server and prints every operation with its surface.
// Run it with Node 26: ORVANO_URL=https://orvano.example.com node fetch-contract.ts
const baseUrl = process.env.ORVANO_URL;
if (!baseUrl) {
  console.error(
    "Set ORVANO_URL to your server's address, for example https://orvano.example.com.",
  );
  process.exit(1);
}

type Hints = { group: string; method: string; surface: string };
type Operation = { operationId?: string; "x-orvano-sdk"?: Hints };
type Document = {
  info: { version: string };
  paths: Record<string, Record<string, Operation>>;
};

const response = await fetch(new URL("/v1/contract/openapi", baseUrl));
if (!response.ok) {
  console.error(`Orvano answered ${response.status}. Check the server logs.`);
  process.exit(1);
}

// Keep the ETag: send it back as If-None-Match and an unchanged contract answers 304 with no body.
console.log(`ETag: ${response.headers.get("etag") ?? "none"}`);

const document = (await response.json()) as Document;
console.log(`API version ${document.info.version}`);
for (const [path, item] of Object.entries(document.paths)) {
  for (const [method, operation] of Object.entries(item)) {
    const surface = operation["x-orvano-sdk"]?.surface ?? "unknown";
    console.log(
      `${operation.operationId ?? "?"} (${surface}): ${method.toUpperCase()} ${path}`,
    );
  }
}
