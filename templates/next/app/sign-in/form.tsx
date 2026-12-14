"use client";

import { useActionState, useId } from "react";

import type { FormState } from "./actions";

const initial: FormState = { error: null };

export function PasswordForm({
  action,
  title,
  submit,
  autoComplete,
}: {
  action: (state: FormState, form: FormData) => Promise<FormState>;
  title: string;
  submit: string;
  autoComplete: "current-password" | "new-password";
}) {
  const [state, run, pending] = useActionState(action, initial);
  const id = useId();
  return (
    <section aria-labelledby={`${id}-title`}>
      <h2 id={`${id}-title`}>{title}</h2>
      <form action={run}>
        <label>
          Email
          <input name="email" type="email" autoComplete="email" required />
        </label>
        <label>
          Password
          <input
            name="password"
            type="password"
            autoComplete={autoComplete}
            minLength={8}
            required
          />
        </label>
        {state.error !== null && <p role="alert">{state.error}</p>}
        <button type="submit" disabled={pending}>
          {submit}
        </button>
      </form>
    </section>
  );
}
