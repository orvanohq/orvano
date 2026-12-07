import { redirect } from "next/navigation";
import { createServerClient } from "orvano/next";

import { signOutEverywhere } from "./actions";
import { ClientSession } from "./client-session";

export default async function Account() {
  const orvano = await createServerClient();
  const current = await orvano.session.get();
  if (current === null) {
    redirect("/sign-in");
  }

  return (
    <>
      <h1>Your account</h1>
      <section aria-labelledby="server-title">
        <h2 id="server-title">On the server</h2>
        <dl>
          <dt>Email</dt>
          <dd data-testid="server-email">{current.user.email}</dd>
          <dt>Session</dt>
          <dd data-testid="server-session">{current.session.id}</dd>
          <dt>Signed in with</dt>
          <dd>{current.session.sign_in_method}</dd>
          <dt>Since</dt>
          <dd>{new Date(current.session.created_at).toUTCString()}</dd>
        </dl>
      </section>
      <ClientSession />
      <form action={signOutEverywhere}>
        <button type="submit" className="secondary">
          Sign out everywhere
        </button>
      </form>
    </>
  );
}
