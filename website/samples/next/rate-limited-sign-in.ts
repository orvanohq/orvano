// app/sign-in/actions.ts: a sign in that names the user's real address to Orvano and tells the user when to try again.
"use server";

import { redirect } from "next/navigation";
import { isOrvanoError } from "orvano";
import { createServerClient } from "orvano/next";

export type SignInState = { error: string | null };

export async function signIn(
  _: SignInState,
  form: FormData,
): Promise<SignInState> {
  // ORVANO_FORWARDING_KEY alone is enough; the options are shown here to name them. The key holds only the
  // auth.forward_client_ip scope. Keep it in the server's environment: never give it a NEXT_PUBLIC_ name.
  const orvano = await createServerClient({
    forwardingKey: process.env.ORVANO_FORWARDING_KEY,
    // One proxy (Vercel, Netlify, Caddy, nginx) appends to X-Forwarded-For. Use 2 behind a CDN plus a proxy.
    trustedProxyHops: 1,
  });
  try {
    await orvano.auth.signInWithPassword({
      email: String(form.get("email") ?? ""),
      password: String(form.get("password") ?? ""),
    });
  } catch (error) {
    // Too many tries from this address, or for this email: Retry-After says when the window ends.
    if (isOrvanoError(error, "auth.rate_limited")) {
      const minutes = Math.ceil((error.retryAfter ?? 60) / 60);
      return {
        error: `Too many tries. Try again in ${minutes} minute${minutes === 1 ? "" : "s"}.`,
      };
    }
    if (isOrvanoError(error, "auth.invalid_credentials")) {
      return { error: "That email and password do not match." };
    }
    throw error;
  }
  redirect("/account");
}
