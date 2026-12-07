// Invites someone to your Orvano organization and emails them the link, then tells you whether the email went out.
// It runs in the browser on your Orvano console's own address, signed in as an admin, where the session cookie is sent.
type InvitationEmail = {
  id: string;
  status: "queued" | "sent" | "failed";
  error: string | null;
  sent_at: string | null;
};

type Invitation = {
  id: string;
  email: string;
  role: "admin" | "developer" | "viewer";
  accept_url: string | null;
  email_delivery: InvitationEmail | null;
  email_skipped: "not_requested" | "smtp_not_configured" | null;
};

type Problem = { code: string; detail: string; hint: string };

// A change made with the console session needs its CSRF token, read from the session.
async function csrfToken(): Promise<string> {
  const response = await fetch("/v1/account/session", {
    credentials: "same-origin",
    headers: { Accept: "application/json" },
  });
  const session = (await response.json()) as { csrf_token: string };
  return session.csrf_token;
}

async function readJson<T>(response: Response): Promise<T> {
  if (!response.ok) {
    const problem = (await response.json()) as Problem;
    throw new Error(`${problem.code}: ${problem.detail} ${problem.hint}`);
  }

  return (await response.json()) as T;
}

export async function inviteByEmail(
  email: string,
  role: Invitation["role"],
): Promise<Invitation> {
  const response = await fetch("/v1/invitations", {
    method: "POST",
    credentials: "same-origin",
    headers: {
      Accept: "application/json",
      "Content-Type": "application/json",
      "Orvano-Csrf": await csrfToken(),
      // A retry with the same key answers the stored result and sends no second email.
      "Idempotency-Key": crypto.randomUUID(),
    },
    // send_email is true by default; it is written out here to show it.
    body: JSON.stringify({ email, role, send_email: true }),
  });
  return readJson<Invitation>(response);
}

// The email goes out in the background, so read the invitation again to see how it went.
export async function emailStatus(
  invitationId: string,
): Promise<InvitationEmail | null> {
  const response = await fetch(`/v1/invitations/${invitationId}`, {
    credentials: "same-origin",
    headers: { Accept: "application/json" },
  });
  return (await readJson<Invitation>(response)).email_delivery;
}

const invitation = await inviteByEmail("ada@example.com", "developer");
if (invitation.email_skipped === "smtp_not_configured") {
  console.log(
    `Email isn't set up, so share the link yourself: ${invitation.accept_url}`,
  );
} else {
  await new Promise((resolve) => setTimeout(resolve, 5000));
  const delivery = await emailStatus(invitation.id);
  console.log(
    delivery?.status === "failed"
      ? `The email failed: ${delivery.error}`
      : `The invite email is ${delivery?.status ?? "not emailed"}`,
  );
}
