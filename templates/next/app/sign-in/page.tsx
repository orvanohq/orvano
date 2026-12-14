import { signIn, signUp } from "./actions";
import { PasswordForm } from "./form";

export default function SignIn() {
  return (
    <>
      <h1>Sign in</h1>
      <PasswordForm
        action={signUp}
        title="Create an account"
        submit="Sign up"
        autoComplete="new-password"
      />
      <PasswordForm
        action={signIn}
        title="Sign in"
        submit="Sign in"
        autoComplete="current-password"
      />
    </>
  );
}
