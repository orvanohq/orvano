import { signUp } from "../actions";
import { PasswordForm } from "../password-form";

export default function SignUp() {
  return (
    <main>
      <h1>Sign up</h1>
      <PasswordForm action={signUp} submit="Sign up" />
    </main>
  );
}
