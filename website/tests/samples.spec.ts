import { expect, test } from "@playwright/test";
import { verifyWebhook } from "../samples/typescript/verify-webhook.ts";

// Spec 0057, AC-25: the docs' webhook sample checks the Standard Webhooks test vector (the import runs its own
// check and throws when it fails); here it also refuses a stale timestamp and a wrong secret.
test.describe("the webhook verification sample", () => {
  const headers = {
    "webhook-id": "msg_p5jXN8AQM9LWM0D4loKWxJek",
    "webhook-timestamp": "1614265330",
    "webhook-signature":
      "v1,bad v1,g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OE=",
  };
  const body = '{"test": 2432232314}';
  const at = new Date(1614265330 * 1000);

  test("accepts the vector among two signatures and refuses a stale time or another secret", () => {
    expect(
      verifyWebhook(
        "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw",
        headers,
        body,
        at,
      ),
    ).toBe(true);
    expect(
      verifyWebhook(
        "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw",
        headers,
        body,
        new Date(at.getTime() + 301_000),
      ),
    ).toBe(false);
    expect(
      verifyWebhook(
        "whsec_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
        headers,
        body,
        at,
      ),
    ).toBe(false);
  });
});
