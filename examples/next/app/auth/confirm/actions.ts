"use server";

import { redirect } from "next/navigation";
import { isOrvanoError } from "orvano";
import { createServerClient } from "orvano/next";

export type ConfirmState = { readonly error: string | null };

// Runs on the button press, not on opening the link, so a mail scanner that opens it signs nobody in.
export async function confirm(
  _: ConfirmState,
  form: FormData,
): Promise<ConfirmState> {
  const orvano = await createServerClient();
  try {
    const result = await orvano.handleEmailLink(form);
    if (result === null) {
      return { error: "This link has no token. Ask for a new one." };
    }
  } catch (error) {
    return {
      error: isOrvanoError(error)
        ? error.detail
        : "Something went wrong. Try again.",
    };
  }
  redirect("/account");
}
