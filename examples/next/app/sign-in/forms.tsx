"use client";

import { useActionState, useId } from "react";

import { sendMagicLink, signIn, signUp, type FormState } from "./actions";

const initial: FormState = { error: null };

function PasswordForm({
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

function MagicLinkForm() {
  const [state, run, pending] = useActionState(sendMagicLink, initial);
  return (
    <section aria-labelledby="magic-link-title">
      <h2 id="magic-link-title">Email me a sign in link</h2>
      <form action={run}>
        <label>
          Email
          <input name="email" type="email" autoComplete="email" required />
        </label>
        {state.error !== null && <p role="alert">{state.error}</p>}
        {state.sent === true && (
          <p role="status">Check your email for the link.</p>
        )}
        <button type="submit" disabled={pending}>
          Send the link
        </button>
      </form>
    </section>
  );
}

export function SignInForms() {
  return (
    <>
      <PasswordForm
        action={signIn}
        title="Sign in"
        submit="Sign in"
        autoComplete="current-password"
      />
      <PasswordForm
        action={signUp}
        title="Create an account"
        submit="Sign up"
        autoComplete="new-password"
      />
      <MagicLinkForm />
    </>
  );
}
