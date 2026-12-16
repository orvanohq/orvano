"use server";

import { randomUUID } from "node:crypto";

import { revalidatePath } from "next/cache";
import { redirect } from "next/navigation";
import { isOrvanoError } from "orvano";
import { createServerClient } from "orvano/next";

export type FormState = { error: string | null };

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
  redirect("/sign-in");
}

/** Uploads the image as the signed in user (who then owns it), then writes the post with the image's file ID. */
export async function createPost(form: FormData): Promise<void> {
  const body = field(form, "message").trim();
  if (body === "") {
    return;
  }
  const orvano = await createServerClient();
  const image = form.get("image");
  let imageId: string | null = null;
  if (image instanceof File && image.size > 0) {
    const stored = await orvano.file.upload("images", {
      file: image,
      name: `${randomUUID()}-${image.name}`,
    });
    imageId = stored.id;
  }
  await orvano.row.create(
    "default",
    "posts",
    imageId === null ? { body } : { body, image: imageId },
  );
  revalidatePath("/");
}
