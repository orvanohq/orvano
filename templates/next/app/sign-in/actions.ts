"use server";

import { redirect } from "next/navigation";
import { isOrvanoError } from "orvano";
import { createServerClient } from "orvano/next";

export type FormState = { readonly error: string | null };

function field(form: FormData, name: string): string {
  const value = form.get(name);
  return typeof value === "string" ? value : "";
}

function message(error: unknown): string {
  return isOrvanoError(error)
    ? error.detail
    : "Something went wrong. Try again.";
}

export async function signUp(_: FormState, form: FormData): Promise<FormState> {
  const orvano = await createServerClient();
  try {
    // The tokens go to httpOnly cookies, never to the page.
    await orvano.auth.signUpWithPassword({
      email: field(form, "email"),
      password: field(form, "password"),
    });
  } catch (error) {
    return { error: message(error) };
  }
  redirect("/");
}

export async function signIn(_: FormState, form: FormData): Promise<FormState> {
  const orvano = await createServerClient();
  try {
    await orvano.auth.signInWithPassword({
      email: field(form, "email"),
      password: field(form, "password"),
    });
  } catch (error) {
    return { error: message(error) };
  }
  redirect("/");
}

export async function signOut(): Promise<void> {
  const orvano = await createServerClient();
  await orvano.session.signOut();
  redirect("/");
}
