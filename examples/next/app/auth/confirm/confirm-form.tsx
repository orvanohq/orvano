"use client";

import { useActionState } from "react";

import { confirm, type ConfirmState } from "./actions";

const initial: ConfirmState = { error: null };

export function ConfirmForm({
  token,
  action,
}: {
  token: string;
  action: string;
}) {
  const [state, run, pending] = useActionState(confirm, initial);
  return (
    <form action={run}>
      <input type="hidden" name="orvano_token" value={token} />
      <input type="hidden" name="orvano_action" value={action} />
      {state.error !== null && <p role="alert">{state.error}</p>}
      <button type="submit" disabled={pending}>
        Sign in
      </button>
    </form>
  );
}
