"use server";

import { redirect } from "next/navigation";
import { createServerClient } from "orvano/next";

export async function signOutEverywhere(): Promise<void> {
  const orvano = await createServerClient();
  try {
    await orvano.session.signOut({ everywhere: true });
  } catch {
    // The cookies are gone; Orvano did not confirm the other sessions ended.
    redirect("/?notice=everywhere-unconfirmed");
  }
  redirect("/");
}
