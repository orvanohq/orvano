// app/auth/confirm/page.tsx: where magic link emails land. Signing in waits for the button, so a mail scanner
// that opens the link signs nobody in.
import type { Metadata } from "next";
import { redirect } from "next/navigation";
import { createServerClient } from "orvano/next";

// Keeps the token out of the Referer header of anything this page loads.
export const metadata: Metadata = { referrer: "no-referrer" };

async function confirm(form: FormData) {
  "use server";
  const orvano = await createServerClient();
  // Reads orvano_token and orvano_action from the form, signs in and writes the cookies.
  await orvano.handleEmailLink(form);
  redirect("/account");
}

export default async function Confirm({
  searchParams,
}: {
  searchParams: Promise<{ orvano_token?: string; orvano_action?: string }>;
}) {
  const { orvano_token = "", orvano_action = "" } = await searchParams;
  return (
    <form action={confirm}>
      <input type="hidden" name="orvano_token" value={orvano_token} />
      <input type="hidden" name="orvano_action" value={orvano_action} />
      <button type="submit">Sign in</button>
    </form>
  );
}
