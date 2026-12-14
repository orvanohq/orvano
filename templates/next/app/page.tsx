import Link from "next/link";
import { createServerClient } from "orvano/next";

import { signOut } from "./sign-in/actions";

// A Server Component: it reads the session from this request's cookies.
export default async function Home() {
  const orvano = await createServerClient();
  const current = await orvano.session.get();

  if (current === null) {
    return (
      <>
        <h1>Welcome</h1>
        <p>
          You are signed out. <Link href="/sign-in">Sign up or sign in</Link>.
        </p>
      </>
    );
  }

  return (
    <>
      <h1>Welcome</h1>
      <p>Signed in as {current.user.email}.</p>
      <form action={signOut}>
        <button type="submit">Sign out</button>
      </form>
    </>
  );
}
