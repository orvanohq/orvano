// app/account/page.tsx: a Server Component that reads the session with this request's cookies.
import { redirect } from "next/navigation";
import { createServerClient } from "orvano/next";

export default async function Account() {
  const orvano = await createServerClient();
  const current = await orvano.session.get();
  if (current === null) {
    redirect("/sign-in");
  }

  return (
    <p>
      Signed in as {current.user.email} since {current.session.created_at}.
    </p>
  );
}
