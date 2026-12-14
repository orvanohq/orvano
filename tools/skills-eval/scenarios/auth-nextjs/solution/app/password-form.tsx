"use client";

import { useActionState } from "react";

import type { FormState } from "./actions";

export function PasswordForm({
  action,
  submit,
}: {
  action: (state: FormState, form: FormData) => Promise<FormState>;
  submit: string;
}) {
  const [state, run, pending] = useActionState(action, { error: null });
  return (
    <form action={run}>
      <label>
        Email
        <input name="email" type="email" autoComplete="email" required />
      </label>
      <label>
        Password
        <input name="password" type="password" minLength={8} required />
      </label>
      {state.error !== null && <p role="alert">{state.error}</p>}
      <button type="submit" disabled={pending}>
        {submit}
      </button>
    </form>
  );
}
