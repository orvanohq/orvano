"use server";

import { revalidatePath } from "next/cache";
import { createServerClient } from "orvano/next";

import type { Database } from "../../orvano-types";

// Typed writes on the notes table (spec 0036): the row, insert and update types come from orvano-types.ts.

function field(form: FormData, name: string): string {
  const value = form.get(name);
  return typeof value === "string" ? value.trim() : "";
}

export async function addNote(form: FormData): Promise<void> {
  const title = field(form, "title");
  if (title === "") {
    return;
  }
  const orvano = await createServerClient<Database>();
  await orvano.db.from("notes").insert({ title });
  revalidatePath("/notes");
}

export async function toggleNote(form: FormData): Promise<void> {
  const orvano = await createServerClient<Database>();
  await orvano.db
    .from("notes")
    .update(field(form, "id"), { done: field(form, "done") !== "true" });
  revalidatePath("/notes");
}

export async function deleteNote(form: FormData): Promise<void> {
  const orvano = await createServerClient<Database>();
  await orvano.db.from("notes").delete(field(form, "id"));
  revalidatePath("/notes");
}
