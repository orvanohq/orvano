import { redirect } from "next/navigation";
import { createServerClient } from "orvano/next";

import { createPost, signOut } from "./actions";
import { LiveBoard } from "./live-board";

// Read on every request: the board is per user and always current.
export const dynamic = "force-dynamic";

interface FileLink {
  readonly url: string | null;
}

export default async function Board() {
  const orvano = await createServerClient();
  const session = await orvano.session.get();
  if (session === null) {
    redirect("/sign-in");
  }
  const { data: posts } = await orvano.db
    .from("posts")
    .select("id,body,image")
    .order("created_at", { desc: true })
    .limit(100);
  return (
    <main>
      <h1>Board</h1>
      <p>Signed in as {session.user.email}</p>
      <form action={signOut}>
        <button type="submit">Sign out</button>
      </form>
      <form action={createPost}>
        <label>
          Message
          <textarea name="message" required />
        </label>
        <label>
          Image
          <input
            name="image"
            type="file"
            accept="image/png,image/jpeg,image/webp"
          />
        </label>
        <button type="submit">Post</button>
      </form>
      <LiveBoard />
      <ul aria-label="Posts">
        {posts.map((post) => {
          const image = post.image as FileLink | null;
          return (
            <li key={String(post.id)}>
              <p>{String(post.body)}</p>
              {image?.url != null && (
                // A plain img: the link is a signed Orvano URL on any host.
                <img src={image.url} alt="" width={160} />
              )}
            </li>
          );
        })}
      </ul>
    </main>
  );
}
