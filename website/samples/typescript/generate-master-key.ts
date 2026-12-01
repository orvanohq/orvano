// Prints a new Orvano master key: base64 of 32 random bytes, the same as `openssl rand -base64 32`.
// Run it with Node 26 on a machine without openssl: node generate-master-key.ts
// Put the output in ORVANO_MASTER_KEY, and back it up apart from your database.
import { randomBytes } from "node:crypto";

const key = randomBytes(32).toString("base64");
console.log(key);
