// A client component: the session from the provider, a call from the browser, and sign out.
"use client";

import { useRouter } from "next/navigation";
import { useOrvano, useSession } from "orvano/next/client";

export function AccountMenu() {
  const orvano = useOrvano();
  const session = useSession();
  const router = useRouter();

  if (session.status !== "signed_in") {
    return null;
  }

  async function changePassword(current: string, next: string) {
    // The browser client fetches an access token from your token route and calls Orvano directly.
    await orvano.auth.changePassword({
      current_password: current,
      new_password: next,
    });
  }

  async function signOut() {
    await orvano.session.signOut();
    // Server Components render again without the cookies.
    router.refresh();
  }

  return (
    <div>
      <span>{session.user.email}</span>
      <button
        type="button"
        onClick={() => void changePassword("old password", "new password")}
      >
        Change password
      </button>
      <button type="button" onClick={() => void signOut()}>
        Sign out
      </button>
    </div>
  );
}
