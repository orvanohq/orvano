"use server";

import { revalidatePath } from "next/cache";
import { createServerClient } from "orvano/next";

export async function uploadAvatar(form: FormData): Promise<void> {
  const file = form.get("avatar");
  if (!(file instanceof File) || file.size === 0) {
    return;
  }
  const orvano = await createServerClient();
  const session = await orvano.session.get();
  if (session === null) {
    return;
  }
  // Uploaded as the signed in user, so the file's owner is that user.
  await orvano.file.upload("avatars", {
    file,
    name: `${session.user.id}/${Date.now()}-${file.name}`,
  });
  revalidatePath("/avatar");
}
