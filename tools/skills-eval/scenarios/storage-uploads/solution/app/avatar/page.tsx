import { redirect } from "next/navigation";
import { createServerClient } from "orvano/next";

import { uploadAvatar } from "./actions";

export default async function Avatar() {
  const orvano = await createServerClient();
  const session = await orvano.session.get();
  if (session === null) {
    redirect("/sign-in");
  }
  // The user may read only their own files, so the newest name in their folder is their avatar.
  const { data: files } = await orvano.file.list("avatars", {
    prefix: `${session.user.id}/`,
    limit: 100,
  });
  const latest = files.at(-1);
  const link =
    latest === undefined
      ? null
      : await orvano.file.signUrl("avatars", latest.id);
  return (
    <main>
      <h1>Your avatar</h1>
      {link !== null && (
        <img src={link.url} alt="Your avatar" width={96} height={96} />
      )}
      <form action={uploadAvatar}>
        <label>
          Avatar
          <input
            name="avatar"
            type="file"
            accept="image/png,image/jpeg"
            required
          />
        </label>
        <button type="submit">Upload</button>
      </form>
    </main>
  );
}
