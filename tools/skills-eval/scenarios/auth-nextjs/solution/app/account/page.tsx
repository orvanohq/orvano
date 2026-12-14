import { redirect } from "next/navigation";
import { createServerClient } from "orvano/next";

import { signOut } from "../actions";

export default async function Account() {
  const orvano = await createServerClient();
  const current = await orvano.session.get();
  if (current === null) {
    redirect("/sign-in");
  }
  return (
    <main>
      <h1>Your account</h1>
      <p>{current.user.email}</p>
      <form action={signOut}>
        <button type="submit">Sign out</button>
      </form>
    </main>
  );
}
