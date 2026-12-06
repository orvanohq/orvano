// Sends a test email through the instance's saved SMTP settings, and prints the SMTP server's answer when it fails.
// It runs in the browser on your Orvano console's own address, signed in as an admin, where the session cookie is sent.
type TestEmail = { to: string; sent_at: string | null };

type Problem = { code: string; title: string; detail: string; hint: string };

// A change made with the console session needs its CSRF token, read from the session.
async function csrfToken(): Promise<string> {
  const response = await fetch("/v1/account/session", {
    credentials: "same-origin",
    headers: { Accept: "application/json" },
  });
  const session = (await response.json()) as { csrf_token: string };
  return session.csrf_token;
}

export async function sendTestEmail(to: string): Promise<TestEmail> {
  const response = await fetch("/v1/email/smtp/test", {
    method: "POST",
    credentials: "same-origin",
    headers: {
      Accept: "application/json",
      "Content-Type": "application/json",
      "Orvano-Csrf": await csrfToken(),
      // A retry with the same key answers the stored result and sends nothing more.
      "Idempotency-Key": crypto.randomUUID(),
    },
    body: JSON.stringify({ to }),
  });
  if (!response.ok) {
    const problem = (await response.json()) as Problem;
    if (problem.code === "email.send_failed") {
      // The detail is the SMTP server's own answer, such as "535 5.7.8 Authentication failed".
      throw new Error(
        `The SMTP server said: ${problem.detail}\n${problem.hint}`,
      );
    }

    throw new Error(`${problem.code}: ${problem.detail} ${problem.hint}`);
  }

  return (await response.json()) as TestEmail;
}

const sent = await sendTestEmail("you@example.com");
console.log(
  `The mail server accepted the test email to ${sent.to} at ${sent.sent_at}`,
);
