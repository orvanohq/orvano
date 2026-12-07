"use server";

import { headers } from "next/headers";
import { redirect } from "next/navigation";
import { isOrvanoError } from "orvano";
import { createServerClient } from "orvano/next";

export type FormState = {
  readonly error: string | null;
  readonly sent?: boolean;
};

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
    // The answer's tokens are null: they went to the cookies.
    await orvano.auth.signUpWithPassword({
      email: field(form, "email"),
      password: field(form, "password"),
    });
  } catch (error) {
    return { error: message(error) };
  }
  redirect("/account");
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
  redirect("/account");
}

export async function sendMagicLink(
  _: FormState,
  form: FormData,
): Promise<FormState> {
  const origin = (await headers()).get("origin");
  if (origin === null) {
    return { error: "The browser sent no Origin header." };
  }
  const orvano = await createServerClient();
  try {
    await orvano.auth.sendMagicLink({
      email: field(form, "email"),
      redirect_url: `${origin}/auth/confirm`,
    });
  } catch (error) {
    return { error: message(error) };
  }
  return { error: null, sent: true };
}
