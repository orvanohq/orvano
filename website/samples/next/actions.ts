// app/sign-in/actions.ts: sign in and out run in Server Actions, which may write cookies.
"use server";

import { redirect } from "next/navigation";
import { isOrvanoError } from "orvano";
import { createServerClient } from "orvano/next";

export type SignInState = { error: string | null };

export async function signIn(
  _: SignInState,
  form: FormData,
): Promise<SignInState> {
  const orvano = await createServerClient();
  try {
    // Both cookies are written here; the answer's access_token and refresh_token are null.
    await orvano.auth.signInWithPassword({
      email: String(form.get("email") ?? ""),
      password: String(form.get("password") ?? ""),
    });
  } catch (error) {
    return {
      error: isOrvanoError(error) ? error.detail : "Something went wrong.",
    };
  }
  redirect("/account");
}

export async function signOutEverywhere(): Promise<void> {
  const orvano = await createServerClient();
  // Deletes both cookies; throws when Orvano did not confirm that every session ended.
  await orvano.session.signOut({ everywhere: true });
  redirect("/");
}
