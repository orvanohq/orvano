// Verifies an Orvano webhook in the Standard Webhooks format with node:crypto alone: the HMAC SHA256 of
// "{webhook-id}.{webhook-timestamp}.{raw body}" under the secret's bytes, compared in constant time against each
// v1 signature in webhook-signature, and a timestamp within five minutes. Run it with Node 26 to check the
// published test vector: node verify-webhook.ts
import { createHmac, timingSafeEqual } from "node:crypto";

export type WebhookHeaders = {
  "webhook-id": string;
  "webhook-timestamp": string;
  "webhook-signature": string;
};

const toleranceSeconds = 5 * 60;

/** True when one v1 signature matches. Pass the raw body exactly as it arrived, before any JSON parse. */
export function verifyWebhook(
  secret: string,
  headers: WebhookHeaders,
  rawBody: string,
  now: Date = new Date(),
): boolean {
  const timestamp = Number(headers["webhook-timestamp"]);
  if (!Number.isInteger(timestamp)) return false;
  if (Math.abs(now.getTime() / 1000 - timestamp) > toleranceSeconds)
    return false;

  const key = Buffer.from(secret.replace(/^whsec_/, ""), "base64");
  const expected = createHmac("sha256", key)
    .update(
      `${headers["webhook-id"]}.${headers["webhook-timestamp"]}.${rawBody}`,
    )
    .digest();

  // During a rotation's grace the header holds two signatures, one per secret: any match is enough.
  return headers["webhook-signature"].split(" ").some((part) => {
    const [version, signature] = part.split(",");
    if (version !== "v1" || !signature) return false;
    const given = Buffer.from(signature, "base64");
    return given.length === expected.length && timingSafeEqual(given, expected);
  });
}

// The Standard Webhooks test vector: this secret, ID, timestamp and body give exactly this signature.
const vector = {
  secret: "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw",
  headers: {
    "webhook-id": "msg_p5jXN8AQM9LWM0D4loKWxJek",
    "webhook-timestamp": "1614265330",
    "webhook-signature": "v1,g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OE=",
  },
  body: '{"test": 2432232314}',
  at: new Date(1614265330 * 1000),
};

if (!verifyWebhook(vector.secret, vector.headers, vector.body, vector.at)) {
  throw new Error("The test vector did not verify.");
}
if (
  verifyWebhook(
    vector.secret,
    vector.headers,
    vector.body.replace("2", "3"),
    vector.at,
  )
) {
  throw new Error("A changed body verified.");
}
console.log("The Standard Webhooks test vector verifies.");
