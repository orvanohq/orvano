import { signIn } from "../actions";
import { PasswordForm } from "../password-form";

export default function SignIn() {
  return (
    <main>
      <h1>Sign in</h1>
      <PasswordForm action={signIn} submit="Sign in" />
    </main>
  );
}
