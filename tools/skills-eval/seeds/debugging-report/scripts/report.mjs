// Prints how many orders the signed in user has. Reads ORVANO_URL, ORVANO_PROJECT, EVAL_EMAIL and EVAL_PASSWORD
// from the environment or .env.local.
import { createClient, isOrvanoError } from "orvano";

const {
  ORVANO_URL: url,
  ORVANO_PROJECT: project,
  EVAL_EMAIL: email,
  EVAL_PASSWORD: password,
} = process.env;
if (!url || !project || !email || !password) {
  console.error(
    "Set ORVANO_URL, ORVANO_PROJECT, EVAL_EMAIL and EVAL_PASSWORD (or put them in .env.local).",
  );
  process.exit(1);
}

const client = createClient({ url, project, storage: null });
try {
  await client.auth.signInWithPassword({ email, password });
  const { data } = await client.db.from("orders").select("id,total").limit(100);
  console.log(`orders: ${data.length}`);
} catch (error) {
  console.error(isOrvanoError(error) ? `${error.code}: ${error.hint}` : error);
  process.exitCode = 1;
} finally {
  client.dispose();
}
