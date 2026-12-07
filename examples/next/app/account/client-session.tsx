"use client";

import { useRouter } from "next/navigation";
import { useState } from "react";
import { useOrvano, useSession } from "orvano/next/client";

// The browser side: the session from the provider, a read straight from the browser, and sign out.
export function ClientSession() {
  const orvano = useOrvano();
  const state = useSession();
  const router = useRouter();
  const [read, setRead] = useState<string | null>(null);

  async function readInBrowser() {
    const current = await orvano.auth.getSession();
    setRead(current.user.email);
  }

  async function signOut() {
    try {
      await orvano.session.signOut();
    } finally {
      // Server Components render again without the cookies; /account then redirects to /sign-in.
      router.refresh();
    }
  }

  return (
    <section aria-labelledby="browser-title">
      <h2 id="browser-title">In the browser</h2>
      <p data-testid="client-status">
        {state.status === "signed_in"
          ? `useSession: signed in as ${state.user.email}`
          : `useSession: ${state.status}`}
      </p>
      <p>
        <button
          type="button"
          className="secondary"
          onClick={() => void readInBrowser()}
        >
          Read the session in the browser
        </button>
      </p>
      {read !== null && (
        <p data-testid="client-read">Read in the browser: {read}</p>
      )}
      <p>
        <button type="button" onClick={() => void signOut()}>
          Sign out
        </button>
      </p>
    </section>
  );
}
